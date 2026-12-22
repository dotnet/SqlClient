// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Configuration;
using System.Data;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.SqlServer.TDS.PreLogin;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies real configuration files activate driver-forwarded handlers and preserve metadata.</summary>
[Collection(AppContextSwitchTestCollection.Name)]
public class AuthenticationConfigurationTest
{
    /// <summary>Open and OpenAsync report missing providers as SqlException, including after cached bootstrap failure.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectionErrorDirectsUsersToRegistrationAndTraces(bool cachedFailure, bool openAsync)
    {
        const SqlAuthenticationMethod method = SqlAuthenticationMethod.ActiveDirectoryDefault;
        SqlAuthenticationProvider.GetProvider(method);
        Type registryType = typeof(SqlAuthenticationProvider).Assembly.GetType(
            "Microsoft.Data.SqlClient.SqlAuthenticationProviderRegistry", throwOnError: true)!;
        object registry = registryType.GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        FieldInfo failureField = registryType.GetField("_bootstrapFailure", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var providers = Assert.IsAssignableFrom<IDictionary>(
            registryType.GetField("_providers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry));
        object? originalFailure = failureField.GetValue(registry);
        object? originalProvider = providers[method];
        providers.Remove(method);
        failureField.SetValue(registry, cachedFailure
            ? ExceptionDispatchInfo.Capture(new ArgumentException("Test configured initializer failure"))
            : null);
        try
        {
            using var server = new TdsServer(new TdsServerArguments
            {
                FedAuthRequiredPreLoginOption = TdsPreLoginFedAuthRequiredOption.FedAuthRequired,
            });
            server.Start();
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Authentication = method,
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false,
                ConnectTimeout = 5,
                ConnectRetryCount = 0,
            };
            using var connection = new SqlConnection(builder.ConnectionString);

            SqlException failure = openAsync
                ? await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync())
                : Assert.Throws<SqlException>(() => connection.Open());
            Assert.Contains("SetProvider", failure.Message);
            Assert.Contains("Microsoft.Data.SqlClient.EventSource", failure.Message);
            Assert.Contains("compatible", failure.Message);
            Assert.Null(failure.InnerException);
            var error = Assert.IsType<SqlError>(Assert.Single(failure.Errors));
            Assert.Equal(builder.DataSource, error.Server);
            Assert.NotEqual(Guid.Empty, failure.ClientConnectionId);
        }
        finally
        {
            failureField.SetValue(registry, originalFailure);
            if (originalProvider is null)
            {
                providers.Remove(method);
            }
            else
            {
                providers[method] = originalProvider;
            }
        }
    }

    /// <summary>
    /// A callback-only Open never uses a registered provider, so it completes while another
    /// thread is still bootstrapping the provider registry.
    /// </summary>
    [Fact]
    public void Open_AccessTokenCallbackDuringBootstrap_DoesNotWaitForBootstrap()
    {
        // Arrange
        using var server = StartFedAuthServer();
        int callbackCount = 0;
        using var connection = CreateCallbackConnection(server, () => callbackCount++);

        // Act
        WithBootstrapOwnedByAnotherThread(connection.Open);

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(1, callbackCount);
    }

    /// <summary>
    /// A callback-only OpenAsync never uses a registered provider, so it completes while another
    /// thread is still bootstrapping the provider registry.
    /// </summary>
    [Fact]
    public void OpenAsync_AccessTokenCallbackDuringBootstrap_DoesNotWaitForBootstrap()
    {
        // Arrange
        using var server = StartFedAuthServer();
        int callbackCount = 0;
        using var connection = CreateCallbackConnection(server, () => callbackCount++);

        // Act
        WithBootstrapOwnedByAnotherThread(() => connection.OpenAsync().GetAwaiter().GetResult());

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(1, callbackCount);
    }

    /// <summary>
    /// Cancelling an OpenAsync that waits for another thread's provider bootstrap completes the
    /// returned task as canceled without waiting for bootstrap or the fixed wait limit.
    /// </summary>
    /// <param name="pooling">Whether the connection uses the connection pool.</param>
    /// <param name="poolV2">Whether pooled connections use <c>ChannelDbConnectionPool</c>.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OpenAsync_CanceledWhileWaitingForBootstrap_ReturnsCanceledTask(
        bool pooling,
        bool poolV2)
    {
        // Arrange
        using var poolScope = new ConnectionPoolVersionScope(poolV2);
        using var server = StartFedAuthServer();
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"localhost,{server.EndPoint.Port}",
            Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault,
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = pooling,
            ConnectTimeout = 5,
            ConnectRetryCount = 0,
        };
        using var connection = new SqlConnection(builder.ConnectionString);
        using var cancellation = new CancellationTokenSource();
        Task? open = null;
        bool completedBeforeCancel = true;
        bool completedAfterCancel = false;

        // Act
        WithBootstrapOwnedByAnotherThread(() =>
        {
            // Without the bootstrap wait, the lookup would fail fast with a missing provider.
            open = connection.OpenAsync(cancellation.Token);
            completedBeforeCancel = ((IAsyncResult)open).AsyncWaitHandle.WaitOne(500);

            // Cancel well inside the fixed 30-second bootstrap wait.
            cancellation.Cancel();
            completedAfterCancel =
                ((IAsyncResult)open).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        });

        // Assert
        Assert.False(completedBeforeCancel);
        Assert.True(completedAfterCancel);
        Assert.True(open!.IsCanceled);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    /// <summary>Starts a simulated server that requires federated authentication.</summary>
    /// <returns>The started server.</returns>
    private static TdsServer StartFedAuthServer()
    {
        var server = new TdsServer(new TdsServerArguments
        {
            FedAuthRequiredPreLoginOption = TdsPreLoginFedAuthRequiredOption.FedAuthRequired,
        });
        server.Start();
        return server;
    }

    /// <summary>
    /// Creates an unpooled connection that obtains its token only from a callback.
    /// </summary>
    /// <param name="server">The simulated server.</param>
    /// <param name="onCallback">Invoked each time the driver requests a token.</param>
    /// <returns>The unopened connection.</returns>
    private static SqlConnection CreateCallbackConnection(TdsServer server, Action onCallback)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"localhost,{server.EndPoint.Port}",
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = false,
            ConnectTimeout = 5,
            ConnectRetryCount = 0,
        };
        return new SqlConnection(builder.ConnectionString)
        {
            AccessTokenCallback = (_, _) =>
            {
                onCallback();
                return Task.FromResult(
                    new SqlAuthenticationToken("token", DateTimeOffset.MaxValue));
            },
        };
    }

    /// <summary>
    /// Runs an action while the shared registry reports bootstrap in progress on another thread,
    /// so any registry lookup the action makes would wait for the fixed 30-second limit.
    /// </summary>
    /// <param name="action">The action to run.</param>
    private static void WithBootstrapOwnedByAnotherThread(Action action)
    {
        // Mark the shared registry as bootstrapping on a thread id that no managed thread uses.
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        Type registryType = typeof(SqlAuthenticationProvider).Assembly.GetType(
            "Microsoft.Data.SqlClient.SqlAuthenticationProviderRegistry", throwOnError: true)!;
        object registry = registryType
            .GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        object sync = registryType.GetField("_sync", Private)!.GetValue(registry)!;
        FieldInfo inProgress = registryType.GetField("_bootstrapInProgress", Private)!;
        FieldInfo threadId = registryType.GetField("_bootstrapThreadId", Private)!;
        FieldInfo completed = registryType.GetField("_bootstrapCompleted", Private)!;
        object? originalInProgress, originalThreadId, originalCompleted;
        lock (sync)
        {
            originalInProgress = inProgress.GetValue(registry);
            originalThreadId = threadId.GetValue(registry);
            originalCompleted = completed.GetValue(registry);
            inProgress.SetValue(registry, true);
            threadId.SetValue(registry, -1);
            completed.SetValue(registry, false);
        }
        try
        {
            action();
        }
        finally
        {
            // Restore state and wake any concurrent lookups from other test collections.
            lock (sync)
            {
                inProgress.SetValue(registry, originalInProgress);
                threadId.SetValue(registry, originalThreadId);
                completed.SetValue(registry, originalCompleted);
                Monitor.PulseAll(sync);
            }
        }
    }

    /// <summary>The driver-forwarded registry honors disabled authentication configuration on both runtimes.</summary>
    [Fact]
    public void DisabledAppConfigDoesNotReadAuthenticationConfiguration()
    {
        Assembly abstractions = typeof(SqlAuthenticationProvider).Assembly;
        Type switches = abstractions.GetType("Microsoft.Data.SqlClient.AuthenticationFeatureSwitches", throwOnError: true)!;
        Type registryType = abstractions.GetType("Microsoft.Data.SqlClient.SqlAuthenticationProviderRegistry", throwOnError: true)!;
        FieldInfo configSwitch = switches.GetField("s_enableAppConfig", BindingFlags.Static | BindingFlags.NonPublic)!;
        FieldInfo discoverySwitch = switches.GetField("s_enableAzureExtensionDiscovery", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? originalConfig = configSwitch.GetValue(null);
        object? originalDiscovery = discoverySwitch.GetValue(null);
        try
        {
            configSwitch.SetValue(null, Enum.Parse(configSwitch.FieldType, "False"));
            discoverySwitch.SetValue(null, Enum.Parse(discoverySwitch.FieldType, "False"));
            object registry = Activator.CreateInstance(registryType, nonPublic: true)!;
            MethodInfo bootstrap = registryType.GetMethod(
                "EnsureBootstrapped", BindingFlags.Instance | BindingFlags.NonPublic)!;
            int reads = 0;
            Func<string, object> reader = _ =>
            {
                reads++;
                throw new InvalidOperationException("Disabled authentication configuration must not be read.");
            };

            bootstrap.Invoke(registry, new object?[] { reader, null, null, true });

            Assert.Equal(0, reads);
        }
        finally
        {
            configSwitch.SetValue(null, originalConfig);
            discoverySwitch.SetValue(null, originalDiscovery);
        }
    }

    /// <summary>Both driver-qualified declarations load the sealed handler and retain every configured value.</summary>
    [Theory]
    [InlineData("SqlAuthenticationProviders", typeof(SqlAuthenticationProviderConfigurationSection))]
    [InlineData("SqlClientAuthenticationProviders", typeof(SqlClientAuthenticationProviderConfigurationSection))]
    public void DriverQualifiedSectionPreservesValues(string sectionName, Type handlerType)
    {
        WithConfiguration(
            $"<section name='{sectionName}' type='{handlerType.FullName}, Microsoft.Data.SqlClient' />",
            $@"<{sectionName} applicationClientId='configured-client' initializerType='Example.Initializer, Example' useWamBroker='false'>
                <providers>
                  <add name='active directory default' type='Example.Provider, Example' customOption='configured-value' />
                </providers>
              </{sectionName}>",
            configuration =>
            {
                var section = Assert.IsAssignableFrom<ConfigurationSection>(
                    configuration.GetSection(sectionName));
                Assert.Equal(handlerType, section.GetType());
                Assert.Equal("Microsoft.Data.SqlClient.Extensions.Abstractions", section.GetType().Assembly.GetName().Name);

                Assert.Equal("configured-client", section.ElementInformation.Properties["applicationClientId"].Value);
                Assert.Equal("Example.Initializer, Example", section.ElementInformation.Properties["initializerType"].Value);
                Assert.Equal("false", section.ElementInformation.Properties["useWamBroker"].Value);
                var providers = Assert.IsType<ProviderSettingsCollection>(
                    section.ElementInformation.Properties["providers"].Value);
                var provider = Assert.Single(providers);
                var providerSettings = Assert.IsType<ProviderSettings>(provider);
                Assert.Equal("active directory default", providerSettings.Name);
                Assert.Equal("Example.Provider, Example", providerSettings.Type);
                Assert.Equal("configured-value", providerSettings.Parameters["customOption"]);
            });
    }

    /// <summary>Empty real sections preserve empty strings and an empty provider collection.</summary>
    [Theory]
    [InlineData("SqlAuthenticationProviders", typeof(SqlAuthenticationProviderConfigurationSection))]
    [InlineData("SqlClientAuthenticationProviders", typeof(SqlClientAuthenticationProviderConfigurationSection))]
    public void DriverQualifiedSectionPreservesDefaults(string sectionName, Type handlerType)
    {
        WithConfiguration(
            $"<section name='{sectionName}' type='{handlerType.FullName}, Microsoft.Data.SqlClient' />",
            $"<{sectionName} />",
            configuration =>
            {
                var section = Assert.IsAssignableFrom<ConfigurationSection>(
                    configuration.GetSection(sectionName));
                Assert.Equal(string.Empty, section.ElementInformation.Properties["applicationClientId"].Value);
                Assert.Equal(string.Empty, section.ElementInformation.Properties["initializerType"].Value);
                Assert.Equal(string.Empty, section.ElementInformation.Properties["useWamBroker"].Value);
                Assert.Empty(Assert.IsType<ProviderSettingsCollection>(
                    section.ElementInformation.Properties["providers"].Value));
            });
    }

    /// <summary>Loads an isolated configuration file and removes it even when an assertion fails.</summary>
    /// <param name="declarations">Configuration section declarations.</param>
    /// <param name="sections">Configuration section values.</param>
    /// <param name="assertConfiguration">Assertions executed while the file exists.</param>
    private static void WithConfiguration(string declarations, string sections, Action<Configuration> assertConfiguration)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"<configuration><configSections>{declarations}</configSections>{sections}</configuration>");
            var fileMap = new ExeConfigurationFileMap { ExeConfigFilename = path };
            Configuration configuration = ConfigurationManager.OpenMappedExeConfiguration(fileMap, ConfigurationUserLevel.None);
            assertConfiguration(configuration);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
