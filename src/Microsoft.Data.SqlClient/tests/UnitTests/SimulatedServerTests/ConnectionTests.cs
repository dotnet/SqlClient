// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Microsoft.SqlServer.TDS;
using Microsoft.SqlServer.TDS.FeatureExtAck;
using Microsoft.SqlServer.TDS.Login7;
using Microsoft.SqlServer.TDS.PreLogin;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests
{
    /// <summary>
    /// Exercises connection establishment and failure handling against simulated TDS servers.
    /// </summary>
    [Collection(SimulatedServerTestCollection.Name)]
    public class ConnectionTests
    {
#if NETFRAMEWORK
        /// <summary>
        /// Opens with TNIR disabled by default or restored through its legacy switch, with MSF off.
        /// </summary>
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task TransparentNetworkIPResolution_DefaultAndOptIn_OpenSucceeds(bool? disabledAppContext, bool useAsync)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.DisableTnirByDefault = disabledAppContext;
            using TdsServer server = new(new TdsServerArguments());
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"127.0.0.1,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                MultiSubnetFailover = false,
                Pooling = false
            };
            using SqlConnection connection = new(builder.ConnectionString);
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

#pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
            Assert.Equal(!(disabledAppContext ?? true), builder.TransparentNetworkIPResolution);
#pragma warning restore 618
            Assert.False(builder.ShouldSerialize("TransparentNetworkIPResolution"));
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal(1, server.Login7Count);
        }
#endif

        /// <summary>
        /// Opens a TCP connection through both public paths with the new default and compatibility opt-out.
        /// </summary>
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task MultiSubnetFailover_DefaultAndOptOut_OpenSucceeds(bool? enabledAppContext, bool useAsync)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.EnableMultiSubnetFailoverByDefault = enabledAppContext;
            using TdsServer server = new(new TdsServerArguments());
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                // tcp: so the default applies to a local server.
                DataSource = $"tcp:127.0.0.1,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false
            };
            using SqlConnection connection = new(builder.ConnectionString);
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            Assert.Equal(enabledAppContext ?? true, builder.MultiSubnetFailover);
            Assert.False(builder.ShouldSerialize("MultiSubnetFailover"));
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal(enabledAppContext ?? true, GetEffectiveMultiSubnetFailover(connection));
            Assert.Equal(1, server.Login7Count);
        }

        /// <summary>
        /// Without a protocol prefix, a local server uses TCP with managed SNI and shared memory
        /// first with native SNI, so the default applies only with managed SNI.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MultiSubnetFailover_Default_LocalNoPrefix_FollowsSniProtocol(bool useAsync)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.EnableMultiSubnetFailoverByDefault = true;
            using TdsServer server = new(new TdsServerArguments());
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"127.0.0.1,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false
            };
            using SqlConnection connection = new(builder.ConnectionString);
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal(LocalAppContextSwitches.UseManagedNetworking, GetEffectiveMultiSubnetFailover(connection));
        }

        private static bool GetEffectiveMultiSubnetFailover(SqlConnection connection) =>
            ((global::Microsoft.Data.SqlClient.Connection.SqlConnectionInternal)connection.InnerConnection).MultiSubnetFailover;

        /// <summary>
        /// A server-sent mirroring partner turns off the default MultiSubnetFailover instead of failing.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MultiSubnetFailover_Default_ServerFailoverPartner_OpenSucceeds(bool useAsync)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.EnableMultiSubnetFailoverByDefault = true;
            using TdsServer server = new(new TdsServerArguments { FailoverPartner = "localhost,1234" });
            server.Start();
            // .NET Framework requires Initial Catalog when the server sends a failover partner.
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"tcp:127.0.0.1,{server.EndPoint.Port}",
                InitialCatalog = "master",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false
            };
            using SqlConnection connection = new(builder.ConnectionString);
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.False(GetEffectiveMultiSubnetFailover(connection));
        }

        /// <summary>
        /// Pool expansion disables default MSF when an earlier connection cached a mirroring partner.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MultiSubnetFailover_Default_CachedFailoverPartner_OpenSucceeds(bool useAsync)
        {
            using LocalAppContextSwitchesHelper switchesHelper = new();
            switchesHelper.EnableMultiSubnetFailoverByDefault = true;
            using TdsServer server = new(new TdsServerArguments { FailoverPartner = "localhost,1234" });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"tcp:127.0.0.1,{server.EndPoint.Port}",
                InitialCatalog = "master",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = true,
                ApplicationName = Guid.NewGuid().ToString()
            };
            using SqlConnection first = new(builder.ConnectionString);
            using SqlConnection second = new(builder.ConnectionString);
            try
            {
                if (useAsync)
                {
                    await first.OpenAsync();
                    await second.OpenAsync();
                }
                else
                {
                    first.Open();
                    second.Open();
                }

                Assert.Equal(ConnectionState.Open, first.State);
                Assert.Equal(ConnectionState.Open, second.State);
                Assert.NotEqual(first.ClientConnectionId, second.ClientConnectionId);
                Assert.Equal(2, server.Login7Count);
                Assert.False(GetEffectiveMultiSubnetFailover(first));
                Assert.False(GetEffectiveMultiSubnetFailover(second));
            }
            finally
            {
                SqlConnection.ClearPool(first);
            }
        }

        /// <summary>
        /// A server-sent mirroring partner still fails when MultiSubnetFailover is set explicitly.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MultiSubnetFailover_Explicit_ServerFailoverPartner_Throws(bool useAsync)
        {
            using TdsServer server = new(new TdsServerArguments { FailoverPartner = "localhost,1234" });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"tcp:127.0.0.1,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                MultiSubnetFailover = true,
                Pooling = false
            };
            using SqlConnection connection = new(builder.ConnectionString);
            if (useAsync)
            {
                await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync());
            }
            else
            {
                Assert.Throws<SqlException>(() => connection.Open());
            }
        }

        /// <summary>
        /// Opens a connection through both public entry points, including managed SNI on Unix.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ConnectionTest(bool useAsync)
        {
            using TdsServer server = new(new TdsServerArguments() { });
            server.Start();
            var connStr = new SqlConnectionStringBuilder()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // No pooling needed; avoids leaking a pooled connection to this ephemeral port
            }.ConnectionString;
            using SqlConnection connection = new(connStr);
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            Assert.Equal(ConnectionState.Open, connection.State);
        }

        [Fact]
        [PlatformSpecific(TestPlatforms.Windows)]
        public void IntegratedAuthConnectionTest()
        {
            using TdsServer server = new(new TdsServerArguments() { });
            server.Start();
            var connStr = new SqlConnectionStringBuilder()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // No pooling needed; avoids leaking a pooled connection to this ephemeral port
            }.ConnectionString;
            SqlConnectionStringBuilder builder = new(connStr);
            builder.IntegratedSecurity = true;
            using SqlConnection connection = new(builder.ConnectionString);
            connection.Open();
        }

        /// <summary>
        /// Runs a test where TDS Server doesn't send encryption info during pre-login response.
        /// The driver is expected to fail when that happens, and terminate the connection during pre-login phase
        /// when client enables encryption using Encrypt=true or uses default encryption setting.
        /// </summary>
        [Fact]
        public async Task RequestEncryption_ServerDoesNotSupportEncryption_ShouldFail()
        {
            using TdsServer server = new(new TdsServerArguments() { Encryption = TDSPreLoginTokenEncryptionType.None });
            server.Start();
            var connStr = new SqlConnectionStringBuilder()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Pooling = false, // Disable pooling so this expected failure does not poison a shared pool
            }.ConnectionString;

            using SqlConnection connection = new(connStr);
            Exception ex = await Assert.ThrowsAsync<SqlException>(async () => await connection.OpenAsync());
            Assert.Contains("The instance of SQL Server you attempted to connect to does not support encryption.", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

#if NET
        /// <summary>
        /// With strict encryption (TDS 8) the client runs the TLS handshake before PRELOGIN. A server that
        /// does the same must accept the login over that TLS session, and the client must not try to
        /// negotiate TLS again inside PRELOGIN. The certificate is pinned with ServerCertificate because
        /// strict encryption always validates it.
        /// </summary>
        [Fact]
        public void Open_StrictEncryptionTlsFirstServer_LogsIn()
        {
            // Arrange
            using X509Certificate2 certificate = TestServerCertificate.Create();
            string certificatePath = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Cert));
                using TdsServer server = new(new TdsServerArguments
                {
                    TlsFirst = true,
                    EncryptionCertificate = certificate,
                });
                server.Start();
                using SqlConnection connection = new(new SqlConnectionStringBuilder
                {
                    DataSource = $"localhost,{server.EndPoint.Port}",
                    Encrypt = SqlConnectionEncryptOption.Strict,
                    ServerCertificate = certificatePath,
                    Pooling = false,
                    ConnectRetryCount = 0,
                }.ConnectionString);

                // Act
                connection.Open();

                // Assert
                Assert.Equal(ConnectionState.Open, connection.State);
                Assert.Equal(1, server.Login7Count);
            }
            finally
            {
                // Cleanup
                File.Delete(certificatePath);
            }
        }

        /// <summary>
        /// Async twin of <see cref="Open_StrictEncryptionTlsFirstServer_LogsIn"/>: an asynchronous open with
        /// strict encryption logs in to a server that runs the TLS handshake before PRELOGIN.
        /// </summary>
        [Fact]
        public async Task OpenAsync_StrictEncryptionTlsFirstServer_LogsIn()
        {
            // Arrange
            using X509Certificate2 certificate = TestServerCertificate.Create();
            string certificatePath = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Cert));
                using TdsServer server = new(new TdsServerArguments
                {
                    TlsFirst = true,
                    EncryptionCertificate = certificate,
                });
                server.Start();
                using SqlConnection connection = new(new SqlConnectionStringBuilder
                {
                    DataSource = $"localhost,{server.EndPoint.Port}",
                    Encrypt = SqlConnectionEncryptOption.Strict,
                    ServerCertificate = certificatePath,
                    Pooling = false,
                    ConnectRetryCount = 0,
                }.ConnectionString);

                // Act
                await connection.OpenAsync();

                // Assert
                Assert.Equal(ConnectionState.Open, connection.State);
                Assert.Equal(1, server.Login7Count);
            }
            finally
            {
                // Cleanup
                File.Delete(certificatePath);
            }
        }
#endif

        /// <summary>
        /// Retries one login SQL error on the same server without sharing a pool with another case.
        /// </summary>
        [Trait("category", "flaky")]
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public async Task TransientFault_RetryEnabled_ShouldSucceed_Async(uint errorCode)
        {
            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                ConnectRetryInterval = 1,
                Encrypt = SqlConnectionEncryptOption.Optional,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = false
                #pragma warning restore 618
#endif
            };

            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);
            await connection.OpenAsync();
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"127.0.0.1,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(2, server.PreLoginCount - server.AbandonedPreLoginCount);
        }

        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_RetryEnabled_ShouldSucceed(uint errorCode)
        {
            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                ConnectRetryInterval = 1,
                Encrypt = SqlConnectionEncryptOption.Optional
            };

            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);
            connection.Open();
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"127.0.0.1,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(2, server.PreLoginCount - server.AbandonedPreLoginCount);
        }

        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public async Task TransientFault_RetryDisabled_ShouldFail_Async(uint errorCode)
        {
            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                ConnectRetryCount = 0,
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // Disable pooling so this expected failure does not poison a shared pool
            };

            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);
            SqlException e = await Assert.ThrowsAsync<SqlException>(async () => await connection.OpenAsync());
            Assert.Equal((int)errorCode, e.Number);
            Assert.Equal(ConnectionState.Closed, connection.State);
            Assert.Equal(1, server.PreLoginCount - server.AbandonedPreLoginCount);
        }

        /// <summary>
        /// Propagates the configured login error when connect retry is disabled.
        /// </summary>
        [Trait("category", "flaky")]
        [Theory]
        [InlineData(40613)]
        [InlineData(42108)]
        [InlineData(42109)]
        public void TransientFault_RetryDisabled_ShouldFail(uint errorCode)
        {
            using TransientTdsErrorTdsServer server = new(
                new TransientTdsErrorTdsServerArguments()
                {
                    IsEnabledTransientError = true,
                    Number = errorCode,
                });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                ConnectRetryCount = 0,
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // Disable pooling so this expected failure does not poison a shared pool
            };

            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);
            SqlException e = Assert.Throws<SqlException>(() => connection.Open());
            Assert.Equal((int)errorCode, e.Number);
            Assert.Equal(ConnectionState.Closed, connection.State);
            Assert.Equal(1, server.PreLoginCount - server.AbandonedPreLoginCount);
        }

        /// <summary>
        /// Retries an aborted physical connection before the next pre-login response is released.
        /// </summary>
        [Trait("category", "flaky")]
        [Trait("category", "probation")]
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Open_NetworkErrorWithConfigurableRetry_ShouldSucceed(bool multiSubnetFailoverEnabled)
        {
            // Arrange
            using GatedTdsServer server = new(new TdsServerArguments(), abortFirstConnection: true);
            server.Start();
            server.WithholdPreLoginResponses();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                Encrypt = SqlConnectionEncryptOption.Optional,
                ConnectTimeout = 30,
                ConnectRetryCount = 0,
                Pooling = false, // Disable pooling to ensure a fresh connection attempt is made
                MultiSubnetFailover = multiSubnetFailoverEnabled,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = multiSubnetFailoverEnabled
                #pragma warning restore 618
#endif
            };

            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);
            // ConnectRetryCount does not retry pre-login resets; use an explicit network-error policy.
            connection.RetryLogicProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlRetryLogicOption
            {
                NumberOfTries = 2,
                DeltaTime = TimeSpan.FromMilliseconds(10),
                TransientErrors = new[] { 0, 64, 233, 10053, 10054 }
            });
            int retries = 0;
            connection.RetryLogicProvider.Retrying += (_, _) => Interlocked.Increment(ref retries);
            // Act
            Task open = Task.Factory.StartNew(() => connection.Open(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                // Assert
                Assert.Same(server.PreLoginBlocked, await Task.WhenAny(
                    server.PreLoginBlocked, open, Task.Delay(TimeSpan.FromSeconds(30))));
                Assert.False(open.IsCompleted);
                Assert.NotNull(server.AbortedSessionId);
                Assert.NotNull(server.BlockedSessionId);
                Assert.NotEqual(server.AbortedSessionId, server.BlockedSessionId);
                Assert.Equal(2, server.PreLoginCount);
                Assert.Equal(0, server.Login7Count);
                Assert.Equal(1, Volatile.Read(ref retries));
            }
            finally
            {
                // Cleanup
                server.ReleasePreLoginResponses();
                await open;
            }
            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"127.0.0.1,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(1, server.Login7Count);
        }

        /// <summary>
        /// Async open retries an aborted connection before the next pre-login response is released.
        /// </summary>
        [Trait("category", "flaky")]
        [Trait("category", "probation")]
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OpenAsync_NetworkErrorWithConfigurableRetry_ShouldSucceed(bool multiSubnetFailoverEnabled)
        {
            // Arrange
            using GatedTdsServer server = new(new TdsServerArguments(), abortFirstConnection: true);
            server.Start();
            server.WithholdPreLoginResponses();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                Encrypt = SqlConnectionEncryptOption.Optional,
                ConnectTimeout = 30,
                ConnectRetryCount = 0,
                Pooling = false,
                MultiSubnetFailover = multiSubnetFailoverEnabled,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = multiSubnetFailoverEnabled
                #pragma warning restore 618
#endif
            };
            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);
            // ConnectRetryCount does not retry pre-login resets; use an explicit network-error policy.
            connection.RetryLogicProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlRetryLogicOption
            {
                NumberOfTries = 2,
                DeltaTime = TimeSpan.FromMilliseconds(10),
                TransientErrors = new[] { 0, 64, 233, 10053, 10054 }
            });
            int retries = 0;
            connection.RetryLogicProvider.Retrying += (_, _) => Interlocked.Increment(ref retries);

            // Act
            Task open = connection.OpenAsync();
            try
            {
                // Assert
                Assert.Same(server.PreLoginBlocked, await Task.WhenAny(
                    server.PreLoginBlocked, open, Task.Delay(TimeSpan.FromSeconds(30))));
                Assert.False(open.IsCompleted);
                Assert.NotNull(server.AbortedSessionId);
                Assert.NotNull(server.BlockedSessionId);
                Assert.NotEqual(server.AbortedSessionId, server.BlockedSessionId);
                Assert.Equal(2, server.PreLoginCount);
                Assert.Equal(0, server.Login7Count);
                Assert.Equal(1, Volatile.Read(ref retries));
            }
            finally
            {
                // Cleanup
                server.ReleasePreLoginResponses();
                await open;
            }
            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"127.0.0.1,{server.EndPoint.Port}", connection.DataSource);
            Assert.Equal(1, server.Login7Count);
        }

        // Reported failure: Assert.Equal() Failure: Values differ
        // Expected: 1
        // Actual:   2
        [Trait("category", "flaky")]
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task NetworkDelay_RetryDisabled_Async(bool multiSubnetFailoverEnabled)
        {
            // Arrange
            using TransientDelayTdsServer server = new(
                new TransientDelayTdsServerArguments()
                {
                    IsEnabledTransientDelay = true,
                    DelayDuration = TimeSpan.FromMilliseconds(1000),
                });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                ConnectTimeout = 30,
                ConnectRetryCount = 0,
                Encrypt = SqlConnectionEncryptOption.Optional,
                MultiSubnetFailover = multiSubnetFailoverEnabled,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = multiSubnetFailoverEnabled,
                #pragma warning restore 618
#endif
            };

            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);

            // Act
            await connection.OpenAsync();

            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"127.0.0.1,{server.EndPoint.Port}", connection.DataSource);

            Assert.Equal(1, server.Login7Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        // CI observed Assert.Equal() failure: expected 1 LOGIN7 message, actual 2.
        [Trait("category", "flaky")]
        public void NetworkDelay_RetryDisabled(bool multiSubnetFailoverEnabled)
        {
            // Arrange
            using TransientDelayTdsServer server = new(
                new TransientDelayTdsServerArguments()
                {
                    IsEnabledTransientDelay = true,
                    DelayDuration = TimeSpan.FromMilliseconds(1000),
                });
            server.Start();
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = "127.0.0.1," + server.EndPoint.Port,
                ConnectRetryCount = 0,
                Encrypt = SqlConnectionEncryptOption.Optional,
                ConnectTimeout = 30,
                MultiSubnetFailover = multiSubnetFailoverEnabled,
#if NETFRAMEWORK
                #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                TransparentNetworkIPResolution = multiSubnetFailoverEnabled,
                #pragma warning restore 618
#endif
            };

            using SimulatedServerPoolScope pool = new(builder);
            using SqlConnection connection = new(builder.ConnectionString);

            // Act
            connection.Open();

            // Assert
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal($"127.0.0.1,{server.EndPoint.Port}", connection.DataSource);

            Assert.Equal(1, server.Login7Count);
        }

        [Fact]
        public void SqlConnectionDbProviderFactoryTest()
        {
            SqlConnection con = new();
            PropertyInfo? dbProviderFactoryProperty = con.GetType().GetProperty("DbProviderFactory", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(dbProviderFactoryProperty);
            DbProviderFactory? factory = dbProviderFactoryProperty.GetValue(con) as DbProviderFactory;
            Assert.NotNull(factory);
            Assert.Same(typeof(SqlClientFactory), factory.GetType());
            Assert.Same(SqlClientFactory.Instance, factory);
        }

        [Fact]
        public void SqlConnectionValidParameters()
        {
            var con = new SqlConnection("Timeout=1234;packet Size=5678 ;;; ;");
            Assert.Equal(1234, con.ConnectionTimeout);
            Assert.Equal(5678, con.PacketSize);
        }

        [Fact]
        public void SqlConnectionEmptyParameters()
        {
            var con = new SqlConnection("Timeout=;packet Size= ;Integrated Security=;");
            //default values are defined in internal class DbConnectionStringDefaults
            Assert.Equal(15, con.ConnectionTimeout);
            Assert.Equal(8000, con.PacketSize);
            Assert.False(new SqlConnectionStringBuilder(con.ConnectionString).IntegratedSecurity);
        }

        [Theory]
        [InlineData("Timeout=null;")]
        [InlineData("Timeout= null;")]
        [InlineData("Timeout=1 1;")]
        [InlineData("Timeout=1a;")]
        [InlineData("Integrated Security=truee")]
        public void SqlConnectionInvalidParameters(string connString)
        {
            Assert.Throws<ArgumentException>(() => new SqlConnection(connString));
        }

        [Fact]
        public async Task ClosedConnectionSchemaRetrieval()
        {
            using SqlConnection connection = new(string.Empty);
            Assert.Throws<InvalidOperationException>(() => connection.GetSchema());
            await Assert.ThrowsAsync<InvalidOperationException>(() => connection.GetSchemaAsync());
        }

        [Theory]
        [InlineData("RandomStringForTargetServer", false, true)]
        [InlineData("RandomStringForTargetServer", true, false)]
        [InlineData(null, false, false)]
        [InlineData("", false, false)]
        public void RetrieveWorkstationId(string? workstation, bool withDispose, bool shouldMatchSetWorkstationId)
        {
            string connectionString = $"Workstation Id={workstation}";
            SqlConnection conn = new(connectionString);
            if (withDispose)
            {
                conn.Dispose();
            }
            string? expected = shouldMatchSetWorkstationId ? workstation : Environment.MachineName;
            Assert.Equal(expected, conn.WorkstationId);
        }

        [OuterLoop("Can take up to 4 seconds")]
        [Fact]
        public void ExceptionsWithMinPoolSizeCanBeHandled()
        {
            string connectionString = $"Data Source={Guid.NewGuid()};uid=random;pwd=asd;Connect Timeout=2; Min Pool Size=3";
            for (int i = 0; i < 2; i++)
            {
                using SqlConnection connection = new(connectionString);
                Exception exception = Record.Exception(() => connection.Open());
                Assert.True(exception is InvalidOperationException || exception is SqlException, $"Unexpected exception: {exception}");
            }
        }

        [Fact]
        public void ConnectionTestInvalidCredentialCombination()
        {
            var cleartextCredsConnStr = "User=test;Password=test;";
            var sspiConnStr = "Integrated Security=true;";
            var testPassword = new SecureString();
            testPassword.MakeReadOnly();
            var sqlCredential = new SqlCredential(string.Empty, testPassword);

            // Verify that SSPI and cleartext username/password are not in the connection string.
            Assert.Throws<ArgumentException>(() => { new SqlConnection(cleartextCredsConnStr, sqlCredential); });

            Assert.Throws<ArgumentException>(() => { new SqlConnection(sspiConnStr, sqlCredential); });

            // Verify that credential may not be set with cleartext username/password or SSPI.
            using (var conn = new SqlConnection(cleartextCredsConnStr))
            {
                Assert.Throws<InvalidOperationException>(() => { conn.Credential = sqlCredential; });
            }

            using (var conn = new SqlConnection(sspiConnStr))
            {
                Assert.Throws<InvalidOperationException>(() => { conn.Credential = sqlCredential; });
            }

            // Verify that connection string with username/password or SSPI may not be set with credential present.
            using (var conn = new SqlConnection(string.Empty, sqlCredential))
            {
                Assert.Throws<InvalidOperationException>(() => { conn.ConnectionString = cleartextCredsConnStr; });

                Assert.Throws<InvalidOperationException>(() => { conn.ConnectionString = sspiConnStr; });
            }
        }

        [Theory]
        [InlineData(SqlAuthenticationMethod.ActiveDirectoryIntegrated)]
        [InlineData(SqlAuthenticationMethod.ActiveDirectoryInteractive)]
        [InlineData(SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow)]
        [InlineData(SqlAuthenticationMethod.ActiveDirectoryManagedIdentity)]
        [InlineData(SqlAuthenticationMethod.ActiveDirectoryMSI)]
        [InlineData(SqlAuthenticationMethod.ActiveDirectoryDefault)]
        [InlineData(SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity)]
        public void ConnectionTestInvalidCredentialAndAuthentication(SqlAuthenticationMethod authentication)
        {
            var connectionString = $"Authentication={authentication}";

            using var testPassword = new SecureString();
            testPassword.MakeReadOnly();
            var credential = new SqlCredential(string.Empty, testPassword);

            Assert.Throws<ArgumentException>(() => new SqlConnection(connectionString, credential));

            // Attempt to set the credential after creation
            using var connection = new SqlConnection(connectionString);
            Assert.Throws<InvalidOperationException>(() => connection.Credential = credential);
        }

        [Fact]
        public void ConnectionTestValidCredentialCombination()
        {
            var testPassword = new SecureString();
            testPassword.MakeReadOnly();
            var sqlCredential = new SqlCredential(string.Empty, testPassword);
            var conn = new SqlConnection(string.Empty, sqlCredential);

            Assert.Equal(sqlCredential, conn.Credential);
        }


        [Theory]
        [InlineData(1)]
        public void ConnectionTimeoutTest(int timeout)
        {
            // A black-hole listener accepts the TCP connection at the OS level but
            // never speaks TDS, so the driver times out waiting for the pre-login
            // response.  The listener is held open for the lifetime of the test, so
            // its port cannot be recycled by another concurrently-running test.
            // Reusing a just-freed ephemeral port was the root cause of this test's
            // flakiness (a sibling server would answer and the connection would
            // unexpectedly succeed).
            //
            // TcpListener does not implement IDisposable on .NET Framework, so it is
            // stopped in a finally block rather than with a using statement.
            TcpListener blackHole = new(IPAddress.Loopback, 0);
            blackHole.Start();
            try
            {
                int port = ((IPEndPoint)blackHole.LocalEndpoint).Port;

                var connStr = new SqlConnectionStringBuilder()
                {
                    // Target 127.0.0.1 explicitly (not "localhost") so the client always
                    // connects to the IPv4 black-hole listener above rather than resolving to
                    // ::1, which would produce connection-refused instead of a pre-login timeout.
                    DataSource = $"127.0.0.1,{port}",
                    ConnectTimeout = timeout,
                    ConnectRetryCount = 0, // Single timeout attempt; no retry that would extend the wall clock
                    Encrypt = SqlConnectionEncryptOption.Optional,
                    Pooling = false, // Disable pooling so this expected timeout failure does not poison a shared pool
                }.ConnectionString;
                using SqlConnection connection = new(connStr);

                // Measure the actual time it took to timeout and compare it with configured timeout
                Stopwatch timer = new();
                Exception? ex = null;

                try
                {
                    timer.Start();
                    connection.Open();
                }
                catch (Exception e)
                {
                    timer.Stop();
                    ex = e;
                }

                Assert.False(timer.IsRunning, "Timer must be stopped.");
                Assert.NotNull(ex);
                Assert.True(timer.Elapsed.TotalSeconds <= timeout + 3,
                    $"The actual timeout {timer.Elapsed.TotalSeconds} is expected to be less than {timeout} plus 3 seconds additional threshold." +
                    $"{Environment.NewLine}{ex}");
            }
            finally
            {
                blackHole.Stop();
            }
        }

        [Theory]
        [InlineData(1)]
        public async Task ConnectionTimeoutTestAsync(int timeout)
        {
            // See ConnectionTimeoutTest for why a held-open black-hole listener is
            // used instead of disposing a server and reusing its port.  TcpListener
            // does not implement IDisposable on .NET Framework, so it is stopped in a
            // finally block rather than with a using statement.
            TcpListener blackHole = new(IPAddress.Loopback, 0);
            blackHole.Start();
            try
            {
                int port = ((IPEndPoint)blackHole.LocalEndpoint).Port;

                var connStr = new SqlConnectionStringBuilder()
                {
                    // Target 127.0.0.1 explicitly (not "localhost") so the client always
                    // connects to the IPv4 black-hole listener above rather than resolving to
                    // ::1, which would produce connection-refused instead of a pre-login timeout.
                    DataSource = $"127.0.0.1,{port}",
                    ConnectTimeout = timeout,
                    ConnectRetryCount = 0, // Single timeout attempt; no retry that would extend the wall clock
                    Encrypt = SqlConnectionEncryptOption.Optional,
                    Pooling = false, // Disable pooling so this expected timeout failure does not poison a shared pool
                }.ConnectionString;
                using SqlConnection connection = new(connStr);

                // Measure the actual time it took to timeout and compare it with configured timeout
                Stopwatch timer = new();
                Exception? ex = null;

                try
                {
                    // The cancellation token is only a safety net: it is set well beyond
                    // ConnectTimeout so the failure we observe is the driver's own connection
                    // timeout, not an external cancellation.
                    using CancellationTokenSource cts = new((timeout + 30) * 1000);
                    timer.Start();
                    await connection.OpenAsync(cts.Token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    timer.Stop();
                    ex = e;
                }

                Assert.False(timer.IsRunning, "Timer must be stopped.");
                Assert.NotNull(ex);
                Assert.True(timer.Elapsed.TotalSeconds <= timeout + 3,
                    $"The actual timeout {timer.Elapsed.TotalSeconds} is expected to be less than {timeout} plus 3 seconds additional threshold." +
                    $"{Environment.NewLine}{ex}");
            }
            finally
            {
                blackHole.Stop();
            }
        }

        [Fact]
        public void ConnectionInvalidTimeoutTest()
        {
            Assert.Throws<ArgumentException>(() =>
            {
                var connectionString = new SqlConnectionStringBuilder()
                {
                    DataSource = "localhost",
                    ConnectTimeout = -5 // Invalid timeout
                }.ConnectionString;
            });

        }

        [Fact]
        public void ConnectionTestWithCultureTH()
        {
            CultureInfo savedCulture = Thread.CurrentThread.CurrentCulture;
            CultureInfo savedUICulture = Thread.CurrentThread.CurrentUICulture;

            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("th-TH");
                Thread.CurrentThread.CurrentUICulture = new CultureInfo("th-TH");

                //TODO: do we even need a server for this test?
                using TdsServer server = new();
                server.Start();
                var connStr = new SqlConnectionStringBuilder()
                {
                    DataSource = $"localhost,{server.EndPoint.Port}",
                    Encrypt = SqlConnectionEncryptOption.Optional,
                    Pooling = false, // No pooling needed; avoids leaking a pooled connection to this ephemeral port
                }.ConnectionString;
                using SqlConnection connection = new(connStr);
                connection.Open();
                Assert.Equal(ConnectionState.Open, connection.State);
            }
            finally
            {
                // Restore saved cultures if necessary
                if (Thread.CurrentThread.CurrentCulture != savedCulture)
                {
                    Thread.CurrentThread.CurrentCulture = savedCulture;
                }

                if (Thread.CurrentThread.CurrentUICulture != savedUICulture)
                {
                    Thread.CurrentThread.CurrentUICulture = savedUICulture;
                }
            }
        }

        [Fact]
        public void ConnectionTestAccessTokenCallbackCombinations()
        {
            var cleartextCredsConnStr = "User=test;Password=test;";
            var sspiConnStr = "Integrated Security=true;";
            var authConnStr = "Authentication=ActiveDirectoryPassword";
            var testPassword = new SecureString();
            testPassword.MakeReadOnly();
            var sqlCredential = new SqlCredential(string.Empty, testPassword);
            Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> callback = (ctx, token) =>
                    Task.FromResult(new SqlAuthenticationToken("invalid", DateTimeOffset.MaxValue));

            // Successes
            using (var conn = new SqlConnection(cleartextCredsConnStr))
            {
                conn.AccessTokenCallback = callback;
                conn.AccessTokenCallback = null;
            }

            using (var conn = new SqlConnection(string.Empty, sqlCredential))
            {
                conn.AccessTokenCallback = null;
                conn.AccessTokenCallback = callback;
            }

            using (var conn = new SqlConnection()
            {
                AccessTokenCallback = callback
            })
            {
                conn.Credential = sqlCredential;
            }

            using (var conn = new SqlConnection()
            {
                AccessTokenCallback = callback
            })
            {
                conn.ConnectionString = cleartextCredsConnStr;
            }

            //Failures
            using (var conn = new SqlConnection(sspiConnStr))
            {
                Assert.Throws<InvalidOperationException>(() =>
                {
                    conn.AccessTokenCallback = callback;
                });
            }

            using (var conn = new SqlConnection(authConnStr))
            {
                Assert.Throws<InvalidOperationException>(() =>
                {
                    conn.AccessTokenCallback = callback;
                });
            }

            using (var conn = new SqlConnection()
            {
                AccessTokenCallback = callback
            })
            {
                Assert.Throws<InvalidOperationException>(() =>
                {
                    conn.ConnectionString = sspiConnStr;
                });
            }

            using (var conn = new SqlConnection()
            {
                AccessTokenCallback = callback
            })
            {
                Assert.Throws<InvalidOperationException>(() =>
                {
                    conn.ConnectionString = authConnStr;
                });
            }
        }

        private static Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> CreateStubCallback() =>
            (ctx, token) => Task.FromResult(new SqlAuthenticationToken("invalid", DateTimeOffset.MaxValue));

        private static async Task OpenConnection(SqlConnection connection, bool openAsync)
        {
            if (openAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }
        }

        /// <summary>
        /// When the server signals FEDAUTHREQUIRED in its pre-login response, a caller-supplied
        /// token must cause the client to honour that response and echo it back in the Login7
        /// federated authentication feature extension. The simulated server rejects a mismatched
        /// echo, so this fails if <c>SqlConnectionInternal.IsAccessTokenProvided</c> stops
        /// accounting for <see cref="SqlConnection.AccessTokenCallback"/>.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AccessTokenCallbackHonorsPreLoginFedAuthRequired(bool openAsync)
        {
            using TdsServer server = new(new TdsServerArguments()
            {
                FedAuthRequiredPreLoginOption = TdsPreLoginFedAuthRequiredOption.FedAuthRequired,
            });
            server.Start();

            string connectionString = new SqlConnectionStringBuilder()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false,
            }.ConnectionString;

            using SqlConnection connection = new(connectionString)
            {
                AccessTokenCallback = CreateStubCallback(),
            };

            await OpenConnection(connection, openAsync);

            Assert.Equal(ConnectionState.Open, connection.State);

#if NETFRAMEWORK
            // Transparent Network IP Resolution is disabled by default whenever the caller supplies
            // a token. Asserting on the decision LoginNoFailover actually applied covers the wiring
            // that a direct test of ShouldDisableTnir cannot.
            Assert.True(GetTnirDisabledDuringLogin(connection));

            using SqlConnection baseline = new(connectionString);
            await OpenConnection(baseline, openAsync);
            Assert.False(GetTnirDisabledDuringLogin(baseline));

            static bool? GetTnirDisabledDuringLogin(SqlConnection connection) =>
                ((global::Microsoft.Data.SqlClient.Connection.SqlConnectionInternal)connection.InnerConnection)
                    .TnirDisabledDuringLogin;
#endif
        }

        /// <summary>
        /// Minimal concrete <see cref="SspiContextProvider"/> so tests can assign a non-null value.
        /// Never used to authenticate, so <see cref="GenerateContext"/> is not exercised.
        /// </summary>
        private sealed class TestSspiContextProvider : SspiContextProvider
        {
            protected override bool GenerateContext(
                ReadOnlySpan<byte> incomingBlob,
                IBufferWriter<byte> outgoingBlobWriter,
                SspiAuthenticationParameters authParams)
                => throw new NotSupportedException();
        }

        /// <summary>
        /// <see cref="ICloneable.Clone"/> retains the source connection's pool group, and therefore
        /// its pool key. It must copy <see cref="SqlConnection.SspiContextProvider"/> too, otherwise
        /// the clone reports no provider while its pool key still carries one, and accepts an access
        /// token that the mutual-exclusivity validation would have rejected.
        /// </summary>
        [Fact]
        public void CloneCopiesSspiContextProvider()
        {
            using SqlConnection source = new("Data Source=localhost");
            SspiContextProvider provider = new TestSspiContextProvider();
            source.SspiContextProvider = provider;

            using SqlConnection clone = (SqlConnection)((ICloneable)source).Clone();

            Assert.Same(provider, clone.SspiContextProvider);
            Assert.Same(provider, clone.PoolGroup.PoolKey.SspiContextProvider);
            Assert.Throws<InvalidOperationException>(() => clone.AccessToken = "token");
        }

        /// <summary>
        /// The <see cref="SqlConnection.Credential"/> setter also rebuilds the pool key, so it must
        /// preserve <see cref="SqlConnection.SspiContextProvider"/> rather than dropping it and
        /// leaving the property and the pool key disagreeing.
        /// </summary>
        [Fact]
        public void CredentialSetterPreservesSspiContextProviderInPoolKey()
        {
            SecureString password = new();
            password.MakeReadOnly();

            using SqlConnection conn = new("Data Source=localhost");
            SspiContextProvider provider = new TestSspiContextProvider();
            conn.SspiContextProvider = provider;

            conn.Credential = new SqlCredential("user", password);

            Assert.Same(provider, conn.SspiContextProvider);
            Assert.Same(provider, conn.PoolGroup.PoolKey.SspiContextProvider);
        }

        /// <summary>
        /// SSPI is an alternative to token-based authentication, so <see cref="SqlConnection.SspiContextProvider"/>
        /// is mutually exclusive with both <see cref="SqlConnection.AccessToken"/> and
        /// <see cref="SqlConnection.AccessTokenCallback"/>, in either assignment order.
        /// </summary>
        [Fact]
        public void SspiContextProviderAndAccessTokenStateAreMutuallyExclusive()
        {
            Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> callback =
                (ctx, token) => Task.FromResult(new SqlAuthenticationToken("invalid", DateTimeOffset.MaxValue));
            string expectedMessage = global::Microsoft.Data.StringsHelper.GetString(
                global::System.Strings.ADP_InvalidMixedUsageOfAccessTokenProperties);

            // Token first, then provider.
            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.AccessToken = "token";
                InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
                    () => conn.SspiContextProvider = new TestSspiContextProvider());
                Assert.Equal(expectedMessage, exception.Message);
            }

            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.AccessTokenCallback = callback;
                InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
                    () => conn.SspiContextProvider = new TestSspiContextProvider());
                Assert.Equal(expectedMessage, exception.Message);
            }

            // Provider first, then token.
            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.SspiContextProvider = new TestSspiContextProvider();
                InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
                    () => conn.AccessToken = "token");
                Assert.Equal(expectedMessage, exception.Message);
            }

            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.SspiContextProvider = new TestSspiContextProvider();
                InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
                    () => conn.AccessTokenCallback = callback);
                Assert.Equal(expectedMessage, exception.Message);
            }
        }

        /// <summary>
        /// Clearing one authentication property must not drop the others from the connection pool key.
        /// The setters rebuild the key on every assignment, and previously hard-coded the sibling
        /// values to null, so clearing one property silently discarded another that was still set.
        /// </summary>
        [Fact]
        public void ClearingOneAuthPropertyPreservesTheOthersInPoolKey()
        {
            Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> callback =
                (ctx, token) => Task.FromResult(new SqlAuthenticationToken("invalid", DateTimeOffset.MaxValue));

            // Clearing the provider must not discard an access token.
            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.AccessToken = "token";
                conn.SspiContextProvider = null;

                Assert.Equal("token", conn.AccessToken);
                Assert.Equal("token", conn.PoolGroup.PoolKey.AccessToken);
            }

            // Clearing the provider must not discard an access token callback.
            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.AccessTokenCallback = callback;
                conn.SspiContextProvider = null;

                Assert.Same(callback, conn.AccessTokenCallback);
                Assert.Same(callback, conn.PoolGroup.PoolKey.AccessTokenCallback);
            }

            // Clearing token state must not discard a context provider.
            using (SqlConnection conn = new("Data Source=localhost"))
            {
                SspiContextProvider provider = new TestSspiContextProvider();
                conn.SspiContextProvider = provider;
                conn.AccessToken = null;

                Assert.Same(provider, conn.SspiContextProvider);
                Assert.Same(provider, conn.PoolGroup.PoolKey.SspiContextProvider);
            }

            using (SqlConnection conn = new("Data Source=localhost"))
            {
                SspiContextProvider provider = new TestSspiContextProvider();
                conn.SspiContextProvider = provider;
                conn.AccessTokenCallback = null;

                Assert.Same(provider, conn.SspiContextProvider);
                Assert.Same(provider, conn.PoolGroup.PoolKey.SspiContextProvider);
            }
        }

        /// <summary>
        /// <see cref="SqlConnection.AccessToken"/> and <see cref="SqlConnection.AccessTokenCallback"/>
        /// are mutually exclusive, so neither setter can ever clobber a live value of the other.
        /// </summary>
        [Fact]
        public void AccessTokenAndAccessTokenCallbackAreMutuallyExclusive()
        {
            Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> callback =
                (ctx, token) => Task.FromResult(new SqlAuthenticationToken("invalid", DateTimeOffset.MaxValue));

            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.AccessTokenCallback = callback;
                Assert.Throws<InvalidOperationException>(() => conn.AccessToken = "token");
            }

            using (SqlConnection conn = new("Data Source=localhost"))
            {
                conn.AccessToken = "token";
                Assert.Throws<InvalidOperationException>(() => conn.AccessTokenCallback = callback);
            }
        }

        [Theory]
        [InlineData(10, 0, 2531)] // SQL Server 2008
        [InlineData(10, 50, 2500)] // SQL Server 2008 R2
        [InlineData(11, 0, 3000)] // SQL Server 2012-2022
        public void ConnectionTestPermittedVersion(int major, int minor, int build)
        {
            Version simulatedServerVersion = new(major, minor, build);

            using TdsServer server = new(
                new TdsServerArguments
                {
                    ServerVersion = simulatedServerVersion,
                });
            server.Start();
            var connStr = new SqlConnectionStringBuilder()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // No pooling needed; avoids leaking a pooled connection to this ephemeral port
            }.ConnectionString;
            using SqlConnection conn = new(connStr);

            conn.Open();
            Assert.Equal(ConnectionState.Open, conn.State);

            Version returnedServerVersion = Version.Parse(conn.ServerVersion);

            Assert.Equal(simulatedServerVersion, returnedServerVersion);
        }

        // Verifies that the client refuses to connect to a SQL Server whose TDS
        // protocol version predates the minimum accepted version (TDS 7.3B). This is
        // genuine client-side coverage: the simulated server emits a real legacy
        // LOGINACK (TDS 7.0 for SQL Server 7.0, TDS 7.1 for SQL Server 2000, or
        // TDS 7.2 for SQL Server 2005). The driver rejects the negotiated version in
        // TryProcessLoginAck via SQL.InvalidTDSVersion(), which surfaces as an InvalidOperationException.
        [Theory]
        [InlineData(7, 0, 623)] // SQL Server 7.0
        [InlineData(8, 0, 194)] // SQL Server 2000 RTM
        [InlineData(8, 0, 384)] // SQL Server 2000 SP1
        [InlineData(9, 0, 2047)] // SQL Server 2005
        public void ConnectionRefusesUnsupportedServerTdsVersion(int major, int minor, int build)
        {
            Version simulatedServerVersion = new(major, minor, build);
            using TdsServer server = new(
                new TdsServerArguments
                {
                    ServerVersion = simulatedServerVersion,
                });
            server.Start();
            var connStr = new SqlConnectionStringBuilder()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // Disable pooling so this expected failure does not poison a shared pool
            }.ConnectionString;
            using SqlConnection conn = new(connStr);

            // The driver receives a LOGINACK advertising a pre-2008 TDS version and
            // refuses it, throwing InvalidOperationException (SQL.InvalidTDSVersion).
            Assert.Throws<InvalidOperationException>(() => conn.Open());
        }



        /// <summary>
        /// Verifies that the client and server settle on the highest vector feature
        /// extension version they have in common, and that a server which reports no support
        /// or does not acknowledge the feature leaves it unnegotiated. Getting this wrong
        /// would make the driver read vector columns in a layout the server did not send.
        /// </summary>
        /// <param name="expectedConnectionResult">Whether the connection is expected to open.</param>
        /// <param name="serverVersion">The version the simulated server supports, or 0xFF for no acknowledgement.</param>
        /// <param name="expectedNegotiatedVersion">The version expected on the wire.</param>
        // Test to verify that the server and client negotiate
        // the common feature extension version.
        // The connection requests the version configured by the Vector Type Support
        // keyword, which defaults to v2 and adds the float16 base type to the
        // float32 support in v1.
        [Theory]
        // A server which supports the same version as the client negotiates that version.
        [InlineData(true, 0x2, 0x2)]
        // A server which supports a later version than the client is capped by the test
        // harness, so the client still sees its own version on the wire. The client's own
        // ceiling is exercised by TestConnRejectsVectorFeatExtVersionAboveClientCeiling.
        [InlineData(true, 0x3, 0x2)]
        // A server which supports only the earlier version negotiates that instead.
        [InlineData(true, 0x1, 0x1)]
        // A server which reports no support at all is rejected.
        [InlineData(false, 0x0, 0x0)]
        // A server which does not acknowledge the feature at all leaves it unnegotiated.
        [InlineData(true, 0xFF, 0x0)]
        public void TestConnWithVectorFeatExtVersionNegotiation(bool expectedConnectionResult, byte serverVersion, byte expectedNegotiatedVersion)
        {
            // Start the test TDS server.
            using var server = new TdsServer();
            server.Start();
            server.ServerSupportedVectorFeatureExtVersion = serverVersion;
            server.EnableVectorFeatureExt = serverVersion == 0xFF ? false : true;

            byte expectedLoginReqFeatureExtId = (byte)TDSFeatureID.VectorSupport;
            byte expectedLoginReqFeatureExtVersion = 0x2;
            byte actualLoginReqFeatureExtId = 0;
            byte actualLoginReqFeatureExtVersion = 0;
            byte actualFeatureExtAckId = 0;
            byte actualFeatureExtAckVersion = 0;
            bool loginValuesFound = false;
            bool responseValuesFound = false;

            server.OnLogin7Validated = loginToken =>
            {
                if (loginToken.FeatureExt != null)
                {
                    var optionToken = loginToken.FeatureExt
                    .OfType<TDSLogin7GenericOptionToken>()
                    .FirstOrDefault(token => token.FeatureID == TDSFeatureID.VectorSupport);

                    if (optionToken != null)
                    {
                        actualLoginReqFeatureExtId = (byte)optionToken.FeatureID;
                        actualLoginReqFeatureExtVersion = optionToken.Data[0];
                        loginValuesFound = true;
                    }
                }
            };

            server.OnAuthenticationResponseCompleted = response =>
            {
                var featureExtAckToken = response
                .OfType<TDSFeatureExtAckToken>()
                .FirstOrDefault();

                if (featureExtAckToken != null)
                {
                    var featureExtensionOption = featureExtAckToken.Options
                    .OfType<TDSFeatureExtAckGenericOption>()
                    .FirstOrDefault(option => option.FeatureID == TDSFeatureID.VectorSupport);

                    if (featureExtensionOption != null)
                    {
                        actualFeatureExtAckId = (byte)featureExtensionOption.FeatureID;
                        actualFeatureExtAckVersion = featureExtensionOption.FeatureAckData[0];
                        responseValuesFound = true;
                    }
                }
            };

            // Connect to the test TDS server.
            var connStr = new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // Disable pooling so an expected failure does not poison a shared pool
            }.ConnectionString;
            using var connection = new SqlConnection(connStr);
            if (expectedConnectionResult)
            {
                connection.Open();
                // Verify that the expected value was sent in the LOGIN packet.
                Assert.Equal(expectedLoginReqFeatureExtId, actualLoginReqFeatureExtId);
                Assert.Equal(expectedLoginReqFeatureExtVersion, actualLoginReqFeatureExtVersion);
                Assert.True(loginValuesFound, "Expected login values not found in the login packet.");
                // Verify that the expected values were received in the TDS response.
                if (server.EnableVectorFeatureExt)
                {
                    Assert.Equal(expectedLoginReqFeatureExtId, actualFeatureExtAckId);
                    Assert.Equal(expectedNegotiatedVersion, actualFeatureExtAckVersion);
                    Assert.True(responseValuesFound, "Expected response values not found in the login response.");
                }
                else
                {
                    Assert.Equal(0x0, actualFeatureExtAckId);
                    Assert.Equal(0x0, actualFeatureExtAckVersion);
                }
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() => connection.Open());
            }
        }

        /// <summary>
        /// Verifies that the driver refuses a vector feature extension acknowledgement whose
        /// version it cannot interpret, rather than trusting it. The simulated server
        /// acknowledges its own version instead of capping it to the client's, which is what
        /// a future server supporting a later payload layout would do.
        /// </summary>
        /// <param name="serverVersion">A version above the client's ceiling.</param>
        // Test that the driver refuses a vector feature extension ack whose version it
        // cannot interpret. The server here acknowledges its own version rather than
        // capping it to the client's, which is what a future server supporting a later
        // layout would do.
        [Theory]
        // One past the client's ceiling.
        [InlineData(0x3)]
        // Well past it.
        [InlineData(0xF)]
        public void TestConnRejectsVectorFeatExtVersionAboveClientCeiling(byte serverVersion)
        {
            using TdsServer server = new();
            server.Start();
            server.EnableVectorFeatureExt = true;
            server.ServerSupportedVectorFeatureExtVersion = serverVersion;
            server.AcknowledgeRawVectorFeatureExtVersion = true;

            byte acknowledgedVersion = 0;

            server.OnAuthenticationResponseCompleted = response =>
            {
                TDSFeatureExtAckGenericOption option = response
                    .OfType<TDSFeatureExtAckToken>()
                    .FirstOrDefault()?
                    .Options
                    .OfType<TDSFeatureExtAckGenericOption>()
                    .FirstOrDefault(o => o.FeatureID == TDSFeatureID.VectorSupport)!;

                if (option != null)
                {
                    acknowledgedVersion = option.FeatureAckData[0];
                }
            };

            string connStr = new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // Disable pooling so this expected failure does not poison a shared pool
                // The ceiling being tested is the client's, so request the highest version
                // the client understands.
                VectorTypeSupport = SqlVectorTypeSupport.V2,
            }.ConnectionString;

            using SqlConnection connection = new(connStr);

            Assert.Throws<InvalidOperationException>(() => connection.Open());

            // Confirms the harness really did send the unsupported version, so the failure
            // above is the client's ceiling rather than an unrelated connection problem.
            Assert.Equal(serverVersion, acknowledgedVersion);
        }

        /// <summary>
        /// Verifies that the driver refuses an acknowledgement above the version this
        /// connection asked for. An explicit V1 setting must preserve text results for
        /// vector columns with a float16 base type, even though the default requests V2.
        /// </summary>
        /// <param name="setting">The version the connection asks for, or null to leave it at the default.</param>
        /// <param name="serverVersion">An acknowledgement above the requested version.</param>
        [Theory]
        [InlineData(null, 0x3)]
        [InlineData(SqlVectorTypeSupport.V1, 0x2)]
        [InlineData(SqlVectorTypeSupport.V2, 0x3)]
        public void TestConnRejectsVectorFeatExtVersionAboveRequested(
            SqlVectorTypeSupport? setting, byte serverVersion)
        {
            using TdsServer server = new();
            server.Start();
            server.EnableVectorFeatureExt = true;
            // The server acknowledges its own version rather than capping it to the
            // client's, which is what a server that does not honour the request would do.
            server.ServerSupportedVectorFeatureExtVersion = serverVersion;
            server.AcknowledgeRawVectorFeatureExtVersion = true;

            byte acknowledgedVersion = 0;

            server.OnAuthenticationResponseCompleted = response =>
            {
                TDSFeatureExtAckGenericOption option = response
                    .OfType<TDSFeatureExtAckToken>()
                    .FirstOrDefault()?
                    .Options
                    .OfType<TDSFeatureExtAckGenericOption>()
                    .FirstOrDefault(o => o.FeatureID == TDSFeatureID.VectorSupport)!;

                if (option != null)
                {
                    acknowledgedVersion = option.FeatureAckData[0];
                }
            };

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // Disable pooling so this expected failure does not poison a shared pool
            };

            if (setting.HasValue)
            {
                builder.VectorTypeSupport = setting.Value;
            }

            using SqlConnection connection = new(builder.ConnectionString);

            Assert.Throws<InvalidOperationException>(() => connection.Open());

            // Confirms the server really did acknowledge its version, so the failure above is the
            // requested version being exceeded rather than an unrelated connection problem.
            Assert.Equal(serverVersion, acknowledgedVersion);
        }

        /// <summary>
        /// Verifies that the version requested at login follows the <c>Vector Type Support</c>
        /// keyword, and that the request is omitted entirely when the keyword asks for no
        /// vector support. The default requests V2, while explicit V1 and Off settings
        /// preserve their compatibility behavior for both synchronous and asynchronous opens.
        /// </summary>
        /// <param name="setting">The keyword value, or null to leave it unset.</param>
        /// <param name="expectRequest">Whether a feature request is expected at login.</param>
        /// <param name="expectedRequestedVersion">The version expected in that request.</param>
        /// <param name="useAsync">Whether to open the connection asynchronously.</param>
        /// <returns>A task that completes after the login request has been verified.</returns>
        // Test that the vector feature extension version requested at login follows the
        // Vector Type Support keyword, and that the request is omitted entirely when the
        // keyword asks for no vector support.
        [Theory]
        [InlineData(null, true, 0x2, false)]
        [InlineData(null, true, 0x2, true)]
        [InlineData(SqlVectorTypeSupport.V1, true, 0x1, false)]
        [InlineData(SqlVectorTypeSupport.V1, true, 0x1, true)]
        [InlineData(SqlVectorTypeSupport.V2, true, 0x2, false)]
        [InlineData(SqlVectorTypeSupport.V2, true, 0x2, true)]
        // Off omits the feature request, leaving vector columns as varchar(max).
        [InlineData(SqlVectorTypeSupport.Off, false, 0x0, false)]
        [InlineData(SqlVectorTypeSupport.Off, false, 0x0, true)]
        public async Task TestVectorFeatExtVersionFollowsConnectionString(
            SqlVectorTypeSupport? setting,
            bool expectRequest,
            byte expectedRequestedVersion,
            bool useAsync)
        {
            using TdsServer server = new();
            server.Start();
            server.EnableVectorFeatureExt = true;
            server.ServerSupportedVectorFeatureExtVersion = 0x2;

            bool requestSeen = false;
            byte requestedVersion = 0;

            server.OnLogin7Validated = loginToken =>
            {
                TDSLogin7GenericOptionToken option = loginToken.FeatureExt?
                    .OfType<TDSLogin7GenericOptionToken>()
                    .FirstOrDefault(t => t.FeatureID == TDSFeatureID.VectorSupport)!;

                if (option != null)
                {
                    requestSeen = true;
                    requestedVersion = option.Data[0];
                }
            };

            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false,
            };

            if (setting.HasValue)
            {
                builder.VectorTypeSupport = setting.Value;
            }

            using SqlConnection connection = new(builder.ConnectionString);
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            Assert.Equal(expectRequest, requestSeen);
            Assert.Equal(expectedRequestedVersion, requestedVersion);
        }

        /// <summary>
        /// Verifies that LOGIN7 sends the USERAGENT payload carrying the connection's application
        /// identity, regardless of whether the server acknowledges the extension.
        /// </summary>
        /// <param name="sendAck">Whether the server acknowledges the USERAGENT extension.</param>
        /// <param name="useAsync">Whether the connection opens asynchronously.</param>
        [Theory]
        // Allow the server to ack.
        [InlineData(true, false)]
        [InlineData(true, true)]
        // Don't allow the server to send an ack.
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task TestConnWithUserAgentFeatureExtension(bool sendAck, bool useAsync)
        {
            // Start the test server.
            using TdsServer server = new();
            server.Start();

            // Configure the server to send a UserAgent ack if desired.
            server.EnableUserAgentFeatureExt = sendAck;

            bool loginFound = false;

            // Captured from LOGIN7 as parsed by the test server
            byte[] observedPayload = Array.Empty<byte>();

            bool firstFeatureIsUserAgent = false;
            bool tokenWasNotNull = false;
            bool dataLengthAtLeast1 = false;

            // Inspect what the client sends in the LOGIN7 packet
            server.OnLogin7Validated = loginToken =>
            {
                var tdsFeatureExt = loginToken.FeatureExt
                                      .OfType<TDSLogin7GenericOptionToken>().ToArray();
                var token = tdsFeatureExt?.FirstOrDefault(t => t.FeatureID == TDSFeatureID.UserAgentSupport);

                // Capture conditions instead of asserting here
                firstFeatureIsUserAgent = tdsFeatureExt?.Length > 0 && tdsFeatureExt[0].FeatureID == TDSFeatureID.UserAgentSupport;
                tokenWasNotNull = token is not null;

                var data = token?.Data ?? Array.Empty<byte>();

                if (data.Length >= 1)
                {
                    dataLengthAtLeast1 = true;
                    observedPayload = data.AsSpan().ToArray();
                }

                loginFound = true;
            };

            // Connect to the test TDS server.
            var connStr = new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false, // No pooling needed; avoids leaking a pooled connection to this ephemeral port
            }.ConnectionString;

            using var connection = new SqlConnection(connStr);
            connection.RegisteredApplication = RegisteredApplication.EntityFrameworkCore;
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            // Verify the connection itself succeeded
            Assert.Equal(ConnectionState.Open, connection.State);

            // Verify client did offer UserAgent and captured conditions hold
            Assert.True(loginFound, "Expected UserAgent extension in LOGIN7");
            Assert.True(firstFeatureIsUserAgent);
            Assert.True(tokenWasNotNull);
            Assert.True(dataLengthAtLeast1);
            Assert.Equal(UserAgent.GetUcs2Bytes(RegisteredApplication.EntityFrameworkCore).ToArray(), observedPayload);

            // TODO: Confirm the server sent an Ack by reading log message from SqlInternalConnectionTds
        }

        /// <summary>
        /// Verifies the application identity cannot be changed once the connection is open, since
        /// it is only reported during login and the getter would otherwise report a value that was
        /// never sent.
        /// </summary>
        [Fact]
        public void RegisteredApplication_CannotBeSet_WhenConnectionIsOpen()
        {
            using TdsServer server = new();
            server.Start();

            var connStr = new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false,
            }.ConnectionString;

            using var connection = new SqlConnection(connStr);
            connection.RegisteredApplication = RegisteredApplication.EntityFrameworkCore;
            connection.Open();

            Assert.Throws<InvalidOperationException>(
                () => connection.RegisteredApplication = RegisteredApplication.SemanticKernel);

            // The connection still reports the identity it logged in with.
            Assert.Equal(RegisteredApplication.EntityFrameworkCore, connection.RegisteredApplication);
        }
    }
}
