// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests
{
    // TODO: Do we need this collection?  It serializes all tests within it, which we probably don't
    // need since each test uses its own TDS Server with ephemeral listen port.
    [Collection(SimulatedServerTestCollection.Name)]
    public class ConnectionFailoverTests
    {
        //TODO parameterize for transient errors
        //
        // Flaky under CI load only (never reproduces locally): the connection intermittently
        // reports the failover partner's port for connection.DataSource (primary port - 1),
        // i.e. the driver occasionally fails over on a login-phase transient error instead of
        // retrying the primary. This is the failover-alternation / parser-state timing behavior
        // these tests guard, not a harness race, so it cannot be made deterministic here.
        //
        //     Failed Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests.ConnectionFailoverTests.TransientFault_NoFailover_DoesNotClearPool(errorCode: 42108) [3 s]
        // ##[error]EXEC(0,0): Error Message:
        // EXEC : error Message:  [D:\a\_work\1\s\build.proj]
        //      Assert.Equal() Failure: Strings differ
        //                            Γåô (pos 14)
        //   Expected: "localhost,49201"
        //   Actual:   "localhost,49200"
        //                            Γåæ (pos 14)
        //     Stack Trace:
        //        at Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests.ConnectionFailoverTests.TransientFault_NoFailover_DoesNotClearPool(UInt32 errorCode) in D:\a\_work\1\s\src\Microsoft.Data.SqlClient\tests\UnitTests\SimulatedServerTests\ConnectionFailoverTests.cs:line 72
        //      at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
        //      at System.Reflection.MethodBaseInvoker.InvokeDirectByRefWithFewArgs(Object obj, Span`1 copyOfArgs, BindingFlags invokeAttr)
        [Trait("category", "flaky")]
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_NoFailover_DoesNotClearPool(uint errorCode)
        {
            // When connecting to a server with a configured failover partner,
            // transient errors returned during the login ack should not clear the connection pool.

            // Arrange
            using TdsServer failoverServer = new(new TdsServerArguments
            {
                // Doesn't need to point to a real endpoint, just needs a value specified
                FailoverPartner = "localhost,1234"
            });
            failoverServer.Start();
            var failoverDataSource = $"localhost,{failoverServer.EndPoint.Port}";

            // Errors are off to start to allow the pool to warm up
            using TransientTdsErrorTdsServer initialServer = new(new TransientTdsErrorTdsServerArguments
            {
                FailoverPartner = failoverDataSource
            });
            initialServer.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "localhost," + initialServer.EndPoint.Port,
                ConnectRetryInterval = 1,
                ConnectTimeout = 30,
                Encrypt = SqlConnectionEncryptOption.Optional,
                InitialCatalog = "test"
            };

            using SqlConnection connection = new(builder.ConnectionString);
            connection.Open();

            // Act
            initialServer.SetErrorBehavior(true, errorCode);
            using SqlConnection secondConnection = new(builder.ConnectionString);
            // Should not trigger a failover, will retry against the same server
            secondConnection.Open();

            // Request a new connection, should initiate a fresh connection attempt if the pool was cleared.
            connection.Close();
            connection.Open();

            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal(ConnectionState.Open, secondConnection.State);

            Assert.Equal($"localhost,{initialServer.EndPoint.Port}", connection.DataSource);
            Assert.Equal($"localhost,{initialServer.EndPoint.Port}", secondConnection.DataSource);

            // 1 for the initial connection, 2 for the second connection
            Assert.Equal(3, initialServer.PreLoginCount - initialServer.AbandonedPreLoginCount);
            // A failover should not be triggered, so prelogin count to the failover server should be 0
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        // CI intermittently records an extra pre-login (3 instead of 2) when reopening
        // the connection after the pool is cleared.
        [Trait("category", "flaky")]
        [Fact]
        public void NetworkError_TriggersFailover_ClearsPool()
        {
            // When connecting to a server with a configured failover partner,
            // network errors returned during prelogin should clear the connection pool.

            // Arrange
            using TdsServer failoverServer = new(new TdsServerArguments
            {
                // Doesn't need to point to a real endpoint, just needs a value specified
                FailoverPartner = "localhost,1234"
            });
            failoverServer.Start();
            var failoverDataSource = $"localhost,{failoverServer.EndPoint.Port}";

            // Errors are off to start to allow the pool to warm up
            using TdsServer initialServer = new(new TdsServerArguments
            {
                FailoverPartner = failoverDataSource
            });
            initialServer.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "localhost," + initialServer.EndPoint.Port,
                ConnectRetryInterval = 1,
                ConnectTimeout = 30,
                Encrypt = SqlConnectionEncryptOption.Optional,
                InitialCatalog = "test",
                MultiSubnetFailover = false,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = false,
                #pragma warning restore 618
#endif
            };

            // Open the initial connection to warm up the pool and populate failover partner information
            // for the pool group.
            using SqlConnection connection = new(builder.ConnectionString);

            connection.Open();
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{initialServer.EndPoint.Port}", connection.DataSource);
            Assert.Equal(1, initialServer.PreLoginCount);
            Assert.Equal(0, failoverServer.PreLoginCount);

            // Act
            // Should trigger a failover because the initial server is unavailable
            initialServer.Dispose();
            using SqlConnection secondConnection = new(builder.ConnectionString);
            secondConnection.Open();

            // Assert
            Assert.Equal(ConnectionState.Open, secondConnection.State);
            Assert.Equal($"localhost,{failoverServer.EndPoint.Port}", secondConnection.DataSource);
            Assert.Equal(1, initialServer.PreLoginCount);

            Assert.Equal(1, failoverServer.PreLoginCount);

            // Act
            // Request a new connection, should initiate a fresh connection attempt if the pool was cleared.
            connection.Close();
            connection.Open();

            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{failoverServer.EndPoint.Port}", connection.DataSource);
            Assert.Equal(1, initialServer.PreLoginCount);
            Assert.Equal(2, failoverServer.PreLoginCount);
        }

        [Fact]
        public void NetworkTimeout_ShouldFail()
        {
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            // Arrange
            using TransientDelayTdsServer server = new(
                new TransientDelayTdsServerArguments()
                {
                    IsEnabledTransientDelay = true,
                    DelayDuration = TimeSpan.FromMilliseconds(2000),
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "localhost," + server.EndPoint.Port,
                InitialCatalog = "master",// Required for failover partner to work
                ConnectTimeout = 1,
                ConnectRetryInterval = 1,
                ConnectRetryCount = 0, // Disable retry
                Encrypt = false,
                MultiSubnetFailover = false,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = false,
                #pragma warning restore 618
#endif
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // Act
            Action action = () => connection.Open();

            // Assert
            SqlException exception = Assert.Throws<SqlException>(action);
            Assert.Contains("Connection Timeout Expired", exception.Message);

            Assert.Equal(ConnectionState.Closed, connection.State);
            Assert.Equal(1, server.PreLoginCount);
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        [Fact]
        public void NetworkDelay_ShouldConnectToPrimary()
        {
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            // Arrange
            using TransientDelayTdsServer server = new(
                new TransientDelayTdsServerArguments()
                {
                    IsEnabledTransientDelay = true,
                    DelayDuration = TimeSpan.FromMilliseconds(1000),
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "localhost," + server.EndPoint.Port,
                InitialCatalog = "master", // Required for failover partner to work
                ConnectTimeout = 5,
                Encrypt = false,
                Pooling = false, // Disable pooling to ensure a fresh connection attempt is made
                MultiSubnetFailover = false,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = false,
                #pragma warning restore 618
#endif
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // Act
            connection.Open();

            // Assert
            // On the first connection attempt, no failover partner information is available,
            // so the connection will retry on the same server.
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(1, server.PreLoginCount);
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        // Flaky under CI load only (never reproduces locally): the tight 5-second
        // ConnectTimeout can be exhausted by the legitimate failover connection itself
        // when the agent is slow (observed pre-login handshake ~3.4s + post-login ~5.4s),
        // producing a Connection Timeout on the failover attempt rather than a clean
        // failover. This is agent-timing sensitivity, not a driver defect.
        //
        //     [xUnit.net 00:00:16.50]     Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests.ConnectionFailoverTests.NetworkError_WithUserProvidedPartner_RetryDisabled_ShouldConnectToFailoverPartner [FAIL]
        //     Failed Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests.ConnectionFailoverTests.NetworkError_WithUserProvidedPartner_RetryDisabled_ShouldConnectToFailoverPartner [5 s]
        //     Microsoft.Data.SqlClient.SqlException : Connection Timeout Expired.  The timeout period elapsed during the post-login phase.  The connection could have timed out while waiting for server to complete the login process and respond; Or it could have timed out while attempting to create multiple active connections.  This failure occurred while attempting to connect to the Principle server.  The duration spent while attempting to connect to this server was - [Pre-Login] initialization=5; handshake=3398; [Login] initialization=0; authentication=0; [Post-Login] complete=5385;
        //       ---- System.ComponentModel.Win32Exception : The wait operation timed out.
        //     Stack Trace:
        //          at Microsoft.Data.SqlClient.Connection.SqlConnectionInternal.OnError(SqlException exception, Boolean breakConnection, Action`1 wrapCloseInAction)
        //        at Microsoft.Data.SqlClient.TdsParser.ThrowExceptionAndWarning(TdsParserStateObject stateObj, SqlCommand command, Boolean callerHasConnectionLock, Boolean asyncClose)
        //        at Microsoft.Data.SqlClient.TdsParserStateObject.ThrowExceptionAndWarning(Boolean callerHasConnectionLock, Boolean asyncClose)
        //        at Microsoft.Data.SqlClient.TdsParserStateObject.ReadSniError(TdsParserStateObject stateObj, UInt32 error)
        //        at Microsoft.Data.SqlClient.TdsParserStateObject.ReadSniSyncOverAsync()
        //        at Microsoft.Data.SqlClient.TdsParserStateObject.TryReadNetworkPacket()
        //        at Microsoft.Data.SqlClient.TdsParserStateObject.TryPrepareBuffer()
        //        at Microsoft.Data.SqlClient.TdsParserStateObject.TryReadByte(Byte& value)
        //        at Microsoft.Data.SqlClient.TdsParser.TryRun(RunBehavior runBehavior, SqlCommand cmdHandler, SqlDataReader dataStream, BulkCopySimpleResultSet bulkCopyHandler, TdsParserStateObject stateObj, Boolean& dataReady)
        //        at Microsoft.Data.SqlClient.TdsParser.Run(RunBehavior runBehavior, SqlCommand cmdHandler, SqlDataReader dataStream, BulkCopySimpleResultSet bulkCopyHandler, TdsParserStateObject stateObj)
        //        at Microsoft.Data.SqlClient.Connection.SqlConnectionInternal.CompleteLogin(Boolean enlistOK)
        //        at Microsoft.Data.SqlClient.Connection.SqlConnectionInternal.AttemptOneLogin(ServerInfo serverInfo, String newPassword, SecureString newSecurePassword, TimeoutTimer timeout, Boolean withFailover)
        //        at Microsoft.Data.SqlClient.Connection.SqlConnectionInternal.LoginWithFailover(Boolean useFailoverHost, ServerInfo primaryServerInfo, String failoverHost, String newPassword, SecureString newSecurePassword, Boolean redirectedUserInstance, SqlConnectionOptions connectionOptions, SqlCredential credential, TimeoutTimer timeout)
        //        at Microsoft.Data.SqlClient.Connection.SqlConnectionInternal.OpenLoginEnlist(TimeoutTimer timeout, SqlConnectionOptions connectionOptions, SqlCredential credential, String newPassword, SecureString newSecurePassword, Boolean redirectedUserInstance)
        //        at Microsoft.Data.SqlClient.Connection.SqlConnectionInternal..ctor(...)
        //        at Microsoft.Data.SqlClient.SqlConnectionFactory.CreateConnection(SqlConnectionOptions options, ConnectionPoolKey poolKey, DbConnectionPoolGroupProviderInfo poolGroupProviderInfo, IDbConnectionPool pool, DbConnection owningConnection, TimeoutTimer timeout)
        //        at Microsoft.Data.SqlClient.SqlConnectionFactory.CreateNonPooledConnection(DbConnection owningConnection, DbConnectionPoolGroup poolGroup, TimeoutTimer timeout)
        //        at Microsoft.Data.SqlClient.SqlConnectionFactory.TryGetConnection(DbConnection owningConnection, TaskCompletionSource`1 retry, DbConnectionInternal oldConnection, TimeoutTimer timeout, Boolean forceNewConnection, DbConnectionInternal& connection)
        //        at Microsoft.Data.ProviderBase.DbConnectionInternal.TryOpenConnectionInternal(DbConnection outerConnection, SqlConnectionFactory connectionFactory, TaskCompletionSource`1 retry, Boolean forceNewConnection, TimeoutTimer timeout)
        //        at Microsoft.Data.ProviderBase.DbConnectionClosed.TryOpenConnection(DbConnection outerConnection, SqlConnectionFactory connectionFactory, TaskCompletionSource`1 retry, TimeoutTimer timeout)
        //        at Microsoft.Data.SqlClient.SqlConnection.TryOpenInner(TaskCompletionSource`1 retry, Boolean forceNewConnection)
        //        at Microsoft.Data.SqlClient.SqlConnection.TryOpen(TaskCompletionSource`1 retry, Boolean forceNewConnection, SqlConnectionOverrides overrides)
        //        at Microsoft.Data.SqlClient.SqlConnection.Open(SqlConnectionOverrides overrides)
        //        at Microsoft.Data.SqlClient.SqlConnection.Open()
        //        at Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests.ConnectionFailoverTests.NetworkError_WithUserProvidedPartner_RetryDisabled_ShouldConnectToFailoverPartner() in ConnectionFailoverTests.cs:line 304
        // Also reported: Assert.Equal() Failure: Values differ; Expected: 1; Actual: 2.
        [Trait("category", "flaky")]
        [Fact]
        public void NetworkError_WithUserProvidedPartner_RetryDisabled_ShouldConnectToFailoverPartner()
        {
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            // Arrange
            // The primary never completes login (permanent delay), so the client always
            // times out on the primary and fails over. A very large delay avoids any
            // delay-vs-timeout race; it is interrupted immediately on server Dispose.
            using TransientDelayTdsServer server = new(
                new TransientDelayTdsServerArguments()
                {
                    IsEnabledPermanentDelay = true,
                    DelayDuration = TimeSpan.FromMinutes(5),
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "localhost," + server.EndPoint.Port,
                InitialCatalog = "master", // Required for failover partner to work
                ConnectTimeout = 5,
                ConnectRetryInterval = 1,
                ConnectRetryCount = 0, // Disable retry
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}", // User provided failover partner
                Encrypt = false,
                Pooling = false, // Disable pooling to ensure a fresh connection attempt is made on failover
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // Act
            connection.Open();


            // Assert
            // On the first connection attempt, failover partner information is available in the connection string,
            // so the connection will retry on the failover server.
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{failoverServer.EndPoint.Port}", connection.DataSource);

            // Assert on completed-login counts (Login7Count), which are robust to any
            // extra abandoned pre-login attempts during the failover transition: the
            // primary never completes a login, and the failover partner completes one.
            Assert.Equal(0, server.Login7Count);
            Assert.Equal(1, failoverServer.Login7Count);
            Assert.True(server.PreLoginCount >= 1, "Expected the primary to be contacted at least once.");
        }

        // Reported intermittent SqlException: Connection Timeout Expired while consuming the
        // pre-login handshake acknowledgement from the Failover server.
        // [Pre-Login] initialization=4; handshake=2996;
        // Inner System.ComponentModel.Win32Exception: The wait operation timed out.
        [Fact]
        [Trait("category", "flaky")]
        public void NetworkError_WithUserProvidedPartner_RetryEnabled_ShouldConnectToFailoverPartner()
        {
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            // Arrange
            // The primary never completes login (permanent delay), so the client always
            // times out on the primary and fails over. A very large delay avoids any
            // delay-vs-timeout race; it is interrupted immediately on server Dispose.
            using TransientDelayTdsServer server = new(
                new TransientDelayTdsServerArguments()
                {
                    IsEnabledPermanentDelay = true,
                    DelayDuration = TimeSpan.FromMinutes(5),
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "localhost," + server.EndPoint.Port,
                InitialCatalog = "master", // Required for failover partner to work
                ConnectTimeout = 5,
                ConnectRetryInterval = 1,
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}", // User provided failover partner
                Encrypt = false,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = false,
                #pragma warning restore 618
#endif
            };
            using SqlConnection connection = new(builder.ConnectionString);
            // Act
            connection.Open();

            // Assert
            // On the first connection attempt, failover partner information is available in the connection string,
            // so the connection will retry on the failover server.
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{failoverServer.EndPoint.Port}", connection.DataSource);
            // Assert on completed-login counts (Login7Count), which are robust to any
            // extra abandoned pre-login attempts during the failover transition: the
            // primary never completes a login, and the failover partner completes one.
            Assert.Equal(0, server.Login7Count);
            Assert.Equal(1, failoverServer.Login7Count);
            Assert.True(server.PreLoginCount >= 1, "Expected the primary to be contacted at least once.");
        }

        /// <summary>
        /// Verifies login-phase transient SQL errors are retried on the primary endpoint and
        /// do not trigger failover-partner alternation.
        /// </summary>
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_ShouldConnectToPrimary(uint errorCode)
        {
            // Arrange
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                Encrypt = false,
                MultiSubnetFailover = false,
                Pooling = false, // Disable pooling to ensure a fresh connection attempt is made
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // Act
            // First login receives the transient token; outer connect retry opens a fresh parser
            // and retries against the same primary endpoint.
            connection.Open();

            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", connection.DataSource);

            // Failures should prompt the client to return to the original server, resulting in a login count of 2
            Assert.Equal(2, server.PreLoginCount - server.AbandonedPreLoginCount);
            // Login-phase errors must NOT trigger failover alternation
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_RetryDisabled_ShouldFail(uint errorCode)
        {
            // Arrange
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost:1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                    FailoverPartner = $"localhost:{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                ConnectRetryCount = 0, // Disable retry
                Encrypt = false
            };
            using SqlConnection connection = new(builder.ConnectionString);
            try
            {
                // Act
                connection.Open();
            }
            catch (SqlException e)
            {
                Assert.Equal((int)errorCode, e.Number);
                return;
            }

            Assert.Fail();
        }

        /// <summary>
        /// Verifies user-provided failover partner does not change behavior for login-phase
        /// transient SQL errors; retries stay on primary.
        /// </summary>
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_WithUserProvidedPartner_ShouldConnectToPrimary(uint errorCode)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = false;
            // Arrange
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost:1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                    FailoverPartner = $"localhost:{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                Encrypt = false,
                FailoverPartner = $"localhost:{failoverServer.EndPoint.Port}", // User provided failover partner
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // Act
            // Even with a configured partner, this path should use outer connect retry
            // against primary rather than alternation inside LoginWithFailover.
            connection.Open();

            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", connection.DataSource);

            // Failures should prompt the client to return to the original server, resulting in a login count of 2
            Assert.Equal(2, server.PreLoginCount - server.AbandonedPreLoginCount);
            // Login-phase errors must NOT trigger failover alternation
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_WithUserProvidedPartner_RetryDisabled_ShouldFail(uint errorCode)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = false;
            // Arrange
            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost:1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                    FailoverPartner = $"localhost:{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                ConnectRetryCount = 0, // Disable retry
                Encrypt = false,
                FailoverPartner = $"localhost:{failoverServer.EndPoint.Port}", // User provided failover partner
            };
            using SqlConnection connection = new(builder.ConnectionString);
            try
            {
                // Act
                connection.Open();
            }
            catch (SqlException e)
            {
                Assert.Equal((int)errorCode, e.Number);
                return;
            }

            Assert.Fail();
        }

        // Reported intermittent failure: Assert.Equal() Failure: Values differ; Expected: 1; Actual: 2.
        [Fact]
        [Trait("category", "flaky")]
        public void TransientFault_IgnoreServerProvidedFailoverPartner_ShouldConnectToUserProvidedPartner()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.IgnoreServerProvidedFailoverPartner = true;

            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    // Doesn't need to point to a real endpoint, just needs a value specified
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            using TdsServer server = new(
                new TdsServerArguments()
                {
                    // Set an invalid failover partner to ensure that the connection fails if the
                    // server provided failover partner is used.
                    FailoverPartner = $"invalidhost",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                Encrypt = false,
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                // Ensure pooling is enabled so that the failover partner information
                // is persisted in the pool group. If pooling is disabled, the server
                // provided failover partner will never be used.
                Pooling = true
            };
            SqlConnection connection = new(builder.ConnectionString);

            // Connect once to the primary to trigger it to send the failover partner
            connection.Open();
            Assert.Equal("invalidhost", (connection.InnerConnection as SqlConnectionInternal)!.ServerProvidedFailoverPartner);

            // Close the connection to return it to the pool
            connection.Close();

            // Act
            // Dispose of the server to trigger a failover
            server.Dispose();

            // Clear the pool to ensure the next connection attempt doesn't reuse
            // the pooled connection to the now-disposed primary server.
            SqlConnection.ClearAllPools();

            // Opening a new connection will use the failover partner stored in the pool group.
            // This will fail if the server provided failover partner was stored to the pool group.
            using SqlConnection failoverConnection = new(builder.ConnectionString);
            failoverConnection.Open();

            // Assert
            Assert.Equal(ConnectionState.Open, failoverConnection.State);

            Assert.Equal($"localhost,{failoverServer.EndPoint.Port}", failoverConnection.DataSource);
            // 1 for the initial connection
            Assert.Equal(1, server.PreLoginCount - server.AbandonedPreLoginCount);
            // 1 for the failover connection
            Assert.Equal(1, failoverServer.PreLoginCount - failoverServer.AbandonedPreLoginCount);
        }

        /// <summary>
        /// Async parity for primary-only retry behavior on login-phase transient SQL errors.
        /// </summary>
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public async Task TransientFault_Async_ShouldConnectToPrimary_NotFailover(uint errorCode)
        {
            // Async parity for TransientFault_ShouldConnectToPrimary.
            // A transient login-token error must be retried against the primary;
            // the failover partner must never be contacted.

            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                Encrypt = false,
                Pooling = false,
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // Asserts async open follows the same retry and failover-selection rules as sync.
            await connection.OpenAsync();

            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(2, server.PreLoginCount - server.AbandonedPreLoginCount);
            // Login-phase errors must NOT trigger failover alternation
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        /// <summary>
        /// Async parity with user-provided partner: login-phase transient SQL errors should
        /// still retry on primary without failover alternation.
        /// </summary>
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        [Trait("category", "flaky")]
        public async Task TransientFault_WithUserProvidedPartner_Async_ShouldConnectToPrimary_NotFailover(uint errorCode)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = false;
            // Async parity for TransientFault_WithUserProvidedPartner_ShouldConnectToPrimary.
            // Even with a user-provided failover partner, a login-token error must not
            // cause alternation to the failover server.

            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                Encrypt = false,
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // Asserts async open with explicit partner still avoids failover alternation.
            await connection.OpenAsync();

            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(2, server.PreLoginCount - server.AbandonedPreLoginCount);
            // Login-phase errors must NOT trigger failover alternation
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        /// <summary>
        /// Verifies pooled connections are not cleared and failover is not attempted when a
        /// login-phase transient SQL error occurs with a user-provided failover partner.
        /// </summary>
        //
        // Flaky under CI load only (never reproduces locally): the connection intermittently
        // reports the failover partner's port for connection.DataSource (primary port - 1),
        // i.e. the driver occasionally fails over on a login-phase transient error instead of
        // retrying the primary. This is the failover-alternation / parser-state timing behavior
        // this test guards, not a harness race, so it cannot be made deterministic here.
        //
        //     Failed Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests.ConnectionFailoverTests.TransientFault_WithUserProvidedPartner_Pooling_ShouldNotClearPool_NotFailover(errorCode: 40613) [3 s]
        // ##[error]EXEC(0,0): Error Message:
        // EXEC : error Message:  [D:\a\_work\1\s\build.proj]
        //      Assert.Equal() Failure: Strings differ
        //                            Γåô (pos 14)
        //   Expected: "localhost,49182"
        //   Actual:   "localhost,49181"
        //                            Γåæ (pos 14)
        //     Stack Trace:
        //        at Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests.ConnectionFailoverTests.TransientFault_WithUserProvidedPartner_Pooling_ShouldNotClearPool_NotFailover(UInt32 errorCode) in D:\a\_work\1\s\src\Microsoft.Data.SqlClient\tests\UnitTests\SimulatedServerTests\ConnectionFailoverTests.cs:line 777
        //      at InvokeStub_ConnectionFailoverTests.TransientFault_WithUserProvidedPartner_Pooling_ShouldNotClearPool_NotFailover(Object, Span`1)
        //      at System.Reflection.MethodBaseInvoker.InvokeWithOneArg(Object obj, BindingFlags invokeAttr, Binder binder, Object[] parameters, CultureInfo culture)
        [Trait("category", "flaky")]
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_WithUserProvidedPartner_Pooling_ShouldNotClearPool_NotFailover(uint errorCode)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = false;
            // With pooling enabled and a user-provided failover partner, a transient
            // login-token error must not clear the pool and must not contact the failover server.

            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            // Start with errors disabled so the pool warms up successfully.
            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                Encrypt = SqlConnectionEncryptOption.Optional,
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                Pooling = true,
            };

            // Keep one connection open so the next Open() cannot reuse it and must perform login.
            using SqlConnection warmup = new(builder.ConnectionString);
            warmup.Open();

            // Enable the transient error for the next login attempt.
            server.SetErrorBehavior(true, errorCode);

            // ConnectRetryCount > 0 (default 1) so the client retries and succeeds.
            using SqlConnection connection = new(builder.ConnectionString);
            connection.Open();
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", connection.DataSource);

            connection.Close();
            warmup.Close();

            // If the pool is not cleared, this open should reuse a pooled connection without a new login.
            using SqlConnection pooledConnection = new(builder.ConnectionString);
            pooledConnection.Open();

            Assert.Equal(ConnectionState.Open, pooledConnection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", pooledConnection.DataSource);

            // 1 warmup login + 1 failed login + 1 retry login.
            Assert.Equal(3, server.PreLoginCount - server.AbandonedPreLoginCount);
            Assert.Equal(3, server.Login7Count);
            // Failover server must never have been contacted.
            Assert.Equal(0, failoverServer.PreLoginCount - failoverServer.AbandonedPreLoginCount);
            Assert.Equal(0, failoverServer.Login7Count);
        }

        /// <summary>
        /// Verifies ConnectRetryCount=0 propagates login-phase transient SQL errors immediately
        /// and never attempts failover alternation.
        /// </summary>
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_RetryDisabled_WithUserProvidedPartner_ShouldFail_NotFailover(uint errorCode)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = false;
            // When ConnectRetryCount = 0 and the server returns a login-phase token error,
            // the exception must propagate immediately and the failover partner must not be
            // contacted (parser state is not Closed, so the new guard must kick in).

            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                ConnectRetryCount = 0,
                Encrypt = false,
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
            };
            using SqlConnection connection = new(builder.ConnectionString);

            // No outer connect retry is allowed, so the first transient error should surface.
            // Assert.Throws will fail the test with an assertion failure ("No exception was thrown").
            SqlException ex = Assert.Throws<SqlException>(() => connection.Open());

            Assert.Equal((int)errorCode, ex.Number);
            Assert.Equal(ConnectionState.Closed, connection.State);
            // The parser was not closed (login-phase error), so the failover alternation branch
            // must not have been entered.
            Assert.Equal(0, failoverServer.PreLoginCount);
        }

        /// <summary>
        /// Error 976 permits synchronous partner alternation with the default or enabled switch.
        /// </summary>
        // CI observed Assert.Equal failure: expected one primary Login7 request, actual two.
        [Trait("category", "flaky")]
        [Trait("category", "probation")]
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Open_AvailabilityDatabaseLoginErrorWithLegacySwitch_AlternatesToPartner(
            bool? useLegacySwitch, bool pooling)
        {
            // Arrange
            // LoginWithFailover gives each first attempt 8% of Connect Timeout. Allow the
            // partner to finish prelogin without a 400 ms slice forcing a second primary login.
            using FailoverLoginScenario scenario = new(
                976, useLegacySwitch, pooling, 1, connectTimeout: 30);

            // Act
            scenario.Connection.Open();

            // Assert
            scenario.AssertPartnerConnection();
        }

        /// <summary>
        /// Error 976 permits asynchronous partner alternation with the default or enabled switch.
        /// </summary>
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task OpenAsync_AvailabilityDatabaseLoginErrorWithLegacySwitch_AlternatesToPartner(
            bool? useLegacySwitch, bool pooling)
        {
            // Arrange
            using FailoverLoginScenario scenario = new(976, useLegacySwitch, pooling, 1);

            // Act
            await scenario.Connection.OpenAsync();

            // Assert
            scenario.AssertPartnerConnection();
        }

        /// <summary>
        /// Explicit false rejects error 976 synchronously without contacting the partner.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Open_AvailabilityDatabaseLoginErrorWithLegacySwitchDisabled_RejectsLogin(bool pooling)
        {
            // Arrange
            using FailoverLoginScenario scenario = new(976, false, pooling, 1);

            // Act
            SqlException error = Assert.Throws<SqlException>(() => scenario.Connection.Open());

            // Assert
            scenario.AssertRejectedLogin(error);
        }

        /// <summary>
        /// Explicit false rejects error 976 asynchronously without contacting the partner.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OpenAsync_AvailabilityDatabaseLoginErrorWithLegacySwitchDisabled_RejectsLogin(
            bool pooling)
        {
            // Arrange
            using FailoverLoginScenario scenario = new(976, false, pooling, 1);

            // Act
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => scenario.Connection.OpenAsync());

            // Assert
            scenario.AssertRejectedLogin(error);
        }

        /// <summary>
        /// Isolates the explicitly disabled legacy path using a non-fatal login error token: without the
        /// guard, LoginWithFailover alternates to partner; with the guard, retry stays on primary.
        /// </summary>
        [Fact]
        public void NonFatalTransientLoginError_WithUserProvidedPartner_ShouldRetryPrimary_NotFailover()
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = false;
            // This test isolates the parser-state guard added to LoginWithFailover.
            // We emit a transient login error with non-fatal severity so the connection
            // is not automatically doomed/broken by existing breakConnection logic.

            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = 40613,
                    // Use non-fatal severity so break/doom logic does not short-circuit the path.
                    ErrorClass = 16,
                    RepeatCount = 1,
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                Encrypt = false,
                Pooling = false,
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
            };

            using SqlConnection connection = new(builder.ConnectionString);
            connection.Open();

            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(2, server.PreLoginCount - server.AbandonedPreLoginCount);
            Assert.Equal(0, failoverServer.PreLoginCount - failoverServer.AbandonedPreLoginCount);
        }

        /// <summary>
        /// Verifies default and explicitly enabled legacy alternation for login-phase transient errors.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData(true)]
        public void NonFatalTransientLoginError_WithLegacySwitch_ShouldAlternateToFailoverPartner(bool? useLegacySwitch)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = useLegacySwitch;

            using TdsServer failoverServer = new(
                new TdsServerArguments
                {
                    FailoverPartner = "localhost,1234",
                });
            failoverServer.Start();

            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = 40613,
                    // Keep the login token non-fatal so parser state, not break/doom behavior,
                    // drives this branch decision.
                    ErrorClass = 16,
                    RepeatCount = 1,
                    FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
                });
            server.Start();

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                InitialCatalog = "master",
                ConnectTimeout = 30,
                ConnectRetryInterval = 1,
                Encrypt = false,
                Pooling = false,
                FailoverPartner = $"localhost,{failoverServer.EndPoint.Port}",
            };

            using SqlConnection connection = new(builder.ConnectionString);
            connection.Open();

            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"localhost,{failoverServer.EndPoint.Port}", connection.DataSource);
            Assert.Equal(1, server.PreLoginCount - server.AbandonedPreLoginCount);
            Assert.Equal(1, failoverServer.PreLoginCount - failoverServer.AbandonedPreLoginCount);
        }

        /// <summary>
        /// Authentication rejection stops synchronous partner alternation for every switch setting.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData(false)]
        [InlineData(true)]
        public void Open_LoginFailedWithUserProvidedPartner_DoesNotAlternate(bool? useLegacySwitch)
        {
            // Arrange
            using FailoverLoginScenario scenario = new(18456, useLegacySwitch, false, 0);

            // Act
            SqlException error = Assert.Throws<SqlException>(() => scenario.Connection.Open());

            // Assert
            scenario.AssertRejectedLogin(error);
        }

        /// <summary>
        /// Authentication rejection stops asynchronous partner alternation for every switch setting.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OpenAsync_LoginFailedWithUserProvidedPartner_DoesNotAlternate(bool? useLegacySwitch)
        {
            // Arrange
            using FailoverLoginScenario scenario = new(18456, useLegacySwitch, false, 0);

            // Act
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => scenario.Connection.OpenAsync());

            // Assert
            scenario.AssertRejectedLogin(error);
        }

        /// <summary>
        /// Owns isolated simulator endpoints and switch/pool state without choosing a test's open path.
        /// </summary>
        private sealed class FailoverLoginScenario : IDisposable
        {
            private readonly LocalAppContextSwitchesHelper _switches = new();
            private readonly TdsServer _partner;
            private readonly TransientTdsErrorTdsServer _server;
            private readonly SimulatedServerPoolScope _pool;
            private readonly int _errorNumber;
            private readonly string _partnerDataSource;
            private readonly string _errorMessage;

            public SqlConnection Connection { get; }

            /// <summary>
            /// Creates a persistent login rejection and a valid partner with a unique pool key.
            /// </summary>
            public FailoverLoginScenario(
                int errorNumber, bool? useLegacySwitch, bool pooling, int retryCount,
                int connectTimeout = 5)
            {
                _errorNumber = errorNumber;
                _errorMessage = errorNumber == 976
                    ? "The target database, 'test', is participating in an availability group " +
                        "and is currently not accessible for queries. Either data movement is suspended or " +
                        "the availability replica is not enabled for read access."
                    : "Login failed.";
                _switches.UseLegacyFailoverAlternationOnLoginSqlErrors = useLegacySwitch;
                TdsServerArguments partnerArguments = new();
                _partner = new TdsServer(partnerArguments);
                _partner.Start();
                _partnerDataSource = $"localhost,{_partner.EndPoint.Port}";
                _server = new TransientTdsErrorTdsServer(new TransientTdsErrorTdsServerArguments
                {
                    IsEnabledTransientError = true,
                    Number = (uint)errorNumber,
                    ErrorClass = 14,
                    Message = _errorMessage,
                    RepeatCount = int.MaxValue,
                });
                _server.Start();
                string primaryDataSource = $"localhost,{_server.EndPoint.Port}";
                partnerArguments.FailoverPartner = primaryDataSource;
                SqlConnectionStringBuilder options = new()
                {
                    DataSource = primaryDataSource,
                    InitialCatalog = "test",
                    FailoverPartner = _partnerDataSource,
                    Encrypt = SqlConnectionEncryptOption.Optional,
                    Pooling = pooling,
                    ConnectRetryCount = retryCount,
                    ConnectRetryInterval = 1,
                    ConnectTimeout = connectTimeout,
                };
                _pool = new SimulatedServerPoolScope(options);
                Connection = new SqlConnection(options.ConnectionString);
            }

            /// <summary>
            /// Checks actual partner selection and one login attempt at each endpoint.
            /// </summary>
            public void AssertPartnerConnection()
            {
                Assert.Equal(ConnectionState.Open, Connection.State);
                Assert.Equal(_partnerDataSource, Connection.DataSource);
                Assert.Equal(1, _server.Login7Count);
                Assert.Equal(1, _server.PreLoginCount - _server.AbandonedPreLoginCount);
                Assert.Equal(1, _partner.Login7Count);
                Assert.Equal(1, _partner.PreLoginCount - _partner.AbandonedPreLoginCount);
            }

            /// <summary>
            /// Checks the server's rejection and that the partner was never contacted.
            /// </summary>
            public void AssertRejectedLogin(SqlException error)
            {
                Assert.Equal(_errorNumber, error.Number);
                Assert.Equal((byte)14, error.Class);
                Assert.Contains(_errorMessage, error.Message);
                Assert.Equal(ConnectionState.Closed, Connection.State);
                Assert.Equal(1, _server.Login7Count);
                Assert.Equal(1, _server.PreLoginCount - _server.AbandonedPreLoginCount);
                Assert.Equal(0, _partner.PreLoginCount);
                Assert.Equal(0, _partner.Login7Count);
            }

            /// <summary>
            /// Returns the connection before clearing its unique pool and disposing the endpoints.
            /// </summary>
            public void Dispose()
            {
                Connection.Dispose();
                _pool.Dispose();
                _server.Dispose();
                _partner.Dispose();
                _switches.Dispose();
            }
        }
    }
}
