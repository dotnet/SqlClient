// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Configuration;
using System.Reflection;

namespace Microsoft.Data.SqlClient.Extensions.Abstractions.Test;

/// <summary>
/// Verifies bootstrap lifecycle with isolated section readers and Azure assembly loaders.
/// </summary>
[Collection(AuthenticationFeatureSwitchTestCollection.Name)]
public class AuthenticationConfigurationBootstrapTest : IDisposable
{
    private readonly AuthenticationFeatureSwitchesHelper _switches = new()
    {
        EnableAppConfig = true,
        EnableAzureExtensionDiscovery = false
    };

    public void Dispose() => _switches.Dispose();

    /// <summary>
    /// Successful bootstrap applies configuration once and never invokes later readers.
    /// </summary>
    [Fact]
    public void EnsureBootstrappedLoadsConfigurationOnce()
    {
        // A reader that fails on reuse distinguishes cached success from repeated bootstrap.
        var registry = new SqlAuthenticationProviderRegistry();
        int reads = 0;

        registry.EnsureBootstrapped(_ =>
        {
            reads++;
            return new SqlClientAuthenticationProviderConfigurationSection();
        });
        registry.EnsureBootstrapped(_ => throw new InvalidOperationException(
            "Completed bootstrap must not read configuration."));

        Assert.Equal(1, reads);
    }

    /// <summary>Concurrent callers wait until the configuration and discovery phases complete.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnsureBootstrappedWaitsForConcurrentBootstrap(bool pauseConfiguration)
    {
        // Arrange: pause the bootstrap owner inside either configuration or Azure discovery.
        var registry = new SqlAuthenticationProviderRegistry();
        _switches.EnableAzureExtensionDiscovery = !pauseConfiguration;
        using var configurationEntered = new ManualResetEventSlim();
        using var continueConfiguration = new ManualResetEventSlim();
        using var waiterStarted = new ManualResetEventSlim();
        int reads = 0;
        int loads = 0;
        Task bootstrap = Task.Run(() => registry.EnsureBootstrapped(
            // getSection: stub for reading the authentication configuration section.
            _ =>
            {
                // Count section reads so the test can verify bootstrap runs only once.
                Interlocked.Increment(ref reads);
                if (pauseConfiguration)
                {
                    // Signal that the owner reached configuration and hold it there for the waiter.
                    configurationEntered.Set();
                    continueConfiguration.Wait();
                }

                // Supply an empty section so no configured providers are activated.
                return new SqlClientAuthenticationProviderConfigurationSection();
            },
            // loadAzureAssembly: stub for loading the Azure extension assembly during discovery.
            () =>
            {
                // Count discovery attempts so the test can distinguish one attempt from none.
                Interlocked.Increment(ref loads);
                if (!pauseConfiguration)
                {
                    // Signal that the owner reached discovery and hold it there for the waiter.
                    configurationEntered.Set();
                    continueConfiguration.Wait();
                }

                // Simulate an unavailable Azure extension without loading an assembly.
                return null;
            }));
        Task? waiter = null;
        try
        {
            Assert.True(configurationEntered.Wait(TimeSpan.FromSeconds(5)));

            // Act: begin a second bootstrap request while the owner is paused.
            waiter = Task.Run(() =>
            {
                waiterStarted.Set();
                registry.EnsureBootstrapped(
                    // getSection: the waiter should return after the owner completes bootstrap
                    // without reading the authentication configuration again.
                    _ =>
                    {
                        // Raise a diagnostic error if the waiter unexpectedly repeats the read.
                        throw new InvalidOperationException("A waiter must not repeat bootstrap.");
                    });
            });
            Assert.True(waiterStarted.Wait(TimeSpan.FromSeconds(5)));

            // Assert: the waiter remains blocked until the owner publishes completion.
            Assert.False(waiter.Wait(TimeSpan.FromMilliseconds(100)));
            continueConfiguration.Set();
            Assert.True(bootstrap.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(waiter.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, reads);
            Assert.Equal(pauseConfiguration ? 0 : 1, loads);
        }
        finally
        {
            // Cleanup: always release the owner so a failed assertion cannot strand a worker.
            continueConfiguration.Set();
            bootstrap.GetAwaiter().GetResult();
            waiter?.GetAwaiter().GetResult();
        }
    }

    /// <summary>A caller that reaches its wait limit fails instead of observing partial state.</summary>
    [Fact]
    public void EnsureBootstrappedWaitTimeoutThrowsDistinctError()
    {
        // Arrange: hold the bootstrap owner until the second caller reaches its short test limit.
        var registry = new SqlAuthenticationProviderRegistry();
        using var configurationEntered = new ManualResetEventSlim();
        using var continueConfiguration = new ManualResetEventSlim();
        Task bootstrap = Task.Run(() => registry.EnsureBootstrapped(_ =>
        {
            configurationEntered.Set();
            continueConfiguration.Wait();
            return new SqlClientAuthenticationProviderConfigurationSection();
        }));
        // Act: request bootstrap with a bounded wait while initialization is still in progress.
        TimeoutException exception;
        try
        {
            Assert.True(configurationEntered.Wait(TimeSpan.FromSeconds(5)));
            exception = Assert.ThrowsAny<TimeoutException>(() => registry.EnsureBootstrapped(
                bootstrapWaitTimeout: TimeSpan.FromMilliseconds(50)));
        }
        finally
        {
            // Cleanup: let the owner finish even when the timeout assertion fails.
            continueConfiguration.Set();
            bootstrap.GetAwaiter().GetResult();
        }

        // Assert: the error identifies an incomplete bootstrap rather than a missing provider.
        Assert.Contains("bootstrap did not complete", exception.Message);
        Assert.Contains("callback", exception.Message);
    }

    /// <summary>Public provider lookup propagates the bootstrap timeout instead of returning null.</summary>
    [Fact]
    public void GetProvider_BootstrapWaitTimeout_ThrowsTimeoutException()
    {
        // Arrange: make the shared registry appear to be bootstrapping on another thread.
        var registry = Assert.IsType<SqlAuthenticationProviderRegistry>(
            typeof(SqlAuthenticationProviderRegistry).GetField(
                "Instance", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
        FieldInfo syncField = typeof(SqlAuthenticationProviderRegistry).GetField(
            "_sync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object sync = syncField.GetValue(registry)!;
        FieldInfo inProgressField = typeof(SqlAuthenticationProviderRegistry).GetField(
            "_bootstrapInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo threadIdField = typeof(SqlAuthenticationProviderRegistry).GetField(
            "_bootstrapThreadId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo completedField = typeof(SqlAuthenticationProviderRegistry).GetField(
            "_bootstrapCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo failureField = typeof(SqlAuthenticationProviderRegistry).GetField(
            "_bootstrapFailure", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object? originalInProgress;
        object? originalThreadId;
        object? originalCompleted;
        object? originalFailure;
        lock (sync)
        {
            originalInProgress = inProgressField.GetValue(registry);
            originalThreadId = threadIdField.GetValue(registry);
            originalCompleted = completedField.GetValue(registry);
            originalFailure = failureField.GetValue(registry);
            inProgressField.SetValue(registry, true);
            threadIdField.SetValue(registry,
                Environment.CurrentManagedThreadId == 1 ? 2 : 1);
            completedField.SetValue(registry, false);
            failureField.SetValue(registry, null);
        }

        // Act: exercise the same provider-lookup path used by the public API.
        TimeoutException exception;
        try
        {
            exception = Assert.ThrowsAny<TimeoutException>(() =>
                SqlAuthenticationProviderRegistry.GetProvider(
                    SqlAuthenticationMethod.ActiveDirectoryDefault,
                    TimeSpan.FromMilliseconds(50)));
        }
        finally
        {
            // Cleanup: restore the shared registry state for the remaining tests.
            lock (sync)
            {
                inProgressField.SetValue(registry, originalInProgress);
                threadIdField.SetValue(registry, originalThreadId);
                completedField.SetValue(registry, originalCompleted);
                failureField.SetValue(registry, originalFailure);
            }
        }

        // Assert: timeout propagates through GetProvider with the localized resource message.
        Assert.Contains("Authentication provider bootstrap did not complete", exception.Message);
        Assert.Equal(AuthenticationStrings.Format(
            "SQL_AuthenticationBootstrapTimeout", 0.05), exception.Message);
    }

    /// <summary>A non-waiting registration path remains usable while bootstrap is in progress.</summary>
    [Fact]
    public void EnsureBootstrappedCanSkipWaitForRegistration()
    {
        // Arrange: pause the bootstrap owner before it can complete.
        var registry = new SqlAuthenticationProviderRegistry();
        using var configurationEntered = new ManualResetEventSlim();
        using var continueConfiguration = new ManualResetEventSlim();
        Task bootstrap = Task.Run(() => registry.EnsureBootstrapped(_ =>
        {
            configurationEntered.Set();
            continueConfiguration.Wait();
            return new SqlClientAuthenticationProviderConfigurationSection();
        }));
        // Act: use the same non-waiting mode as SetProvider on another thread.
        Task? registrationPath = null;
        try
        {
            Assert.True(configurationEntered.Wait(TimeSpan.FromSeconds(5)));
            registrationPath = Task.Run(() =>
                registry.EnsureBootstrapped(waitForBootstrap: false));

            // Assert: the registration path returns without waiting for the owner.
            Assert.True(registrationPath.Wait(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            // Cleanup: release the bootstrap owner regardless of the assertion result.
            continueConfiguration.Set();
            bootstrap.GetAwaiter().GetResult();
            registrationPath?.GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Recoverable reading and activation failures are tolerated without retrying configuration.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnsureBootstrappedToleratesConfigurationFailureWithoutRetry(bool retrieval)
    {
        var registry = new SqlAuthenticationProviderRegistry();
        int reads = 0;
        var section = new SqlClientAuthenticationProviderConfigurationSection();
        section.ElementInformation.Properties["initializerType"].Value =
            typeof(object).AssemblyQualifiedName;
        var expected = new InvalidOperationException("Test section retrieval failure");

        using var listener = new AuthenticationTraceListener();
        registry.EnsureBootstrapped(_ =>
        {
            reads++;
            if (retrieval)
            {
                throw expected;
            }
            return section;
        });
        registry.EnsureBootstrapped(_ =>
            throw new InvalidOperationException("Completed bootstrap must not retry."));

        Assert.Contains(listener.Messages, message => message.Contains(retrieval
            ? expected.Message
            : typeof(object).AssemblyQualifiedName!));
        Assert.Equal(1, reads);
    }

    /// <summary>
    /// Azure discovery follows recoverable config failures, preserves valid options and providers,
    /// and still respects the discovery switch.
    /// </summary>
    [Theory]
    [InlineData("read", true)]
    [InlineData("read", false)]
    [InlineData("initializer", true)]
    [InlineData("initializer", false)]
    [InlineData("provider", true)]
    [InlineData("provider", false)]
    public void EnsureBootstrappedDiscoversAzureAfterConfigurationFailure(
        string failureAt, bool discovery)
    {
        _switches.EnableAzureExtensionDiscovery = discovery;
        var registry = new SqlAuthenticationProviderRegistry();
        var section = new SqlClientAuthenticationProviderConfigurationSection();
        section.ElementInformation.Properties["applicationClientId"].Value = "configured-client";
        section.ElementInformation.Properties["useWamBroker"].Value = "true";
        if (failureAt == "initializer")
        {
            section.ElementInformation.Properties["initializerType"].Value =
                typeof(object).AssemblyQualifiedName;
        }
        section.Providers.Add(new ProviderSettings(
            "Active Directory Integrated", typeof(ConfiguredProvider).AssemblyQualifiedName));
        if (failureAt == "provider")
        {
            section.Providers.Add(new ProviderSettings(
                "Active Directory Interactive", typeof(object).AssemblyQualifiedName));
        }
        section.Providers.Add(new ProviderSettings(
            "Active Directory Service Principal", typeof(ConfiguredProvider).AssemblyQualifiedName));
        int reads = 0;
        int loads = 0;
        ActiveDirectoryAuthenticationProviderOptions? options = null;
        ThrowingProvider.OnConstructed = value => options = value;
        using var listener = new AuthenticationTraceListener();
        try
        {
            registry.EnsureBootstrapped(_ =>
            {
                reads++;
                if (failureAt == "read")
                {
                    throw new InvalidOperationException("Test configuration retrieval failure");
                }
                return section;
            }, () =>
            {
                loads++;
                return typeof(ThrowingProvider).Assembly;
            });
            registry.EnsureBootstrapped(
                _ => throw new InvalidOperationException("Configuration must not be retried."),
                () => throw new InvalidOperationException("Discovery must not be retried."));

            Assert.Equal(1, reads);
            Assert.Equal(discovery ? 1 : 0, loads);
            if (discovery)
            {
                Assert.NotNull(options);
                Assert.Equal(failureAt == "read" ? null : "configured-client",
                    options.ApplicationClientId);
                Assert.Equal(failureAt != "read", options.UseWamBroker);
            }
            else
            {
                Assert.Null(options);
            }
            Assert.Contains(listener.Messages, message => message.Contains(failureAt == "read"
                ? "Test configuration retrieval failure"
                : typeof(object).AssemblyQualifiedName!));
            if (failureAt != "read")
            {
                // Configuration wins over application registrations and discovered defaults.
                Assert.False(registry.Register(
                    SqlAuthenticationMethod.ActiveDirectoryIntegrated, new ConfiguredProvider()));
                Assert.False(registry.Register(
                    SqlAuthenticationMethod.ActiveDirectoryServicePrincipal, new ConfiguredProvider()));
            }
            Assert.Equal(!discovery && failureAt == "read", registry.Register(
                SqlAuthenticationMethod.ActiveDirectoryInteractive, new ConfiguredProvider(),
                SqlAuthenticationProviderRegistry.RegistrationTier.Default));
        }
        finally
        {
            ThrowingProvider.OnConstructed = null;
        }
    }

    /// <summary>
    /// Fatal errors escape uncached and release the in-progress state in the finally block.
    /// </summary>
    [Fact]
    public void EnsureBootstrappedDoesNotCacheFatalFailure()
    {
        // Simulate a fatal runtime failure without exhausting memory in the test process.
        _switches.EnableAzureExtensionDiscovery = true;
        var registry = new SqlAuthenticationProviderRegistry();
        var expected = new OutOfMemoryException("Test fatal configuration failure");
        bool discoveryAttempted = false;

        Assert.Same(expected, Assert.Throws<OutOfMemoryException>(() =>
            registry.EnsureBootstrapped(_ => throw expected, () =>
            {
                discoveryAttempted = true;
                return typeof(ThrowingProvider).Assembly;
            })));
        Assert.False(discoveryAttempted);
        // A second attempt must actually read, proving the in-progress flag was released.
        int reads = 0;
        registry.EnsureBootstrapped(_ =>
        {
            reads++;
            return new SqlClientAuthenticationProviderConfigurationSection();
        });

        Assert.Equal(1, reads);
    }

    /// <summary>
    /// Same-thread reentry returns immediately rather than recursively loading configuration.
    /// </summary>
    [Fact]
    public void EnsureBootstrappedAllowsReentrantAccess()
    {
        // Reenter while the outer reader holds the bootstrap lock on this same thread.
        var registry = new SqlAuthenticationProviderRegistry();
        int reads = 0;

        registry.EnsureBootstrapped(_ =>
        {
            reads++;
            registry.EnsureBootstrapped(_ =>
                throw new InvalidOperationException("Reentry must not recursively bootstrap."));
            return new SqlClientAuthenticationProviderConfigurationSection();
        });

        Assert.Equal(1, reads);
    }

    /// <summary>
    /// Disabling configuration prevents even a failing reader from being invoked.
    /// </summary>
    [Fact]
    public void EnsureBootstrappedHonorsConfigurationSwitch()
    {
        // Override only the cached switch so process-wide AppContext state remains untouched.
        _switches.EnableAppConfig = false;

        new SqlAuthenticationProviderRegistry().EnsureBootstrapped(_ =>
            throw new InvalidOperationException("Disabled configuration must not be read."));
    }

    /// <summary>Relaxed parsing completes bootstrap after configuration reading or broker-value errors.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnsureBootstrappedToleratesConfigurationErrors(bool retrieval)
    {
        var section = new SqlClientAuthenticationProviderConfigurationSection();
        section.ElementInformation.Properties["useWamBroker"].Value = "invalid";
        int reads = 0;
        var registry = new SqlAuthenticationProviderRegistry();

        registry.EnsureBootstrapped(_ =>
        {
            reads++;
            if (retrieval)
            {
                throw new ConfigurationErrorsException("Test section retrieval failure");
            }
            return section;
        });
        registry.EnsureBootstrapped(_ => throw new InvalidOperationException(
            "Successful relaxed bootstrap must not retry."));

        Assert.Equal(1, reads);
    }

    /// <summary>Provides a valid configured registration without acquiring real tokens.</summary>
    public sealed class ConfiguredProvider : SqlAuthenticationProvider
    {
        public override bool IsSupported(SqlAuthenticationMethod authenticationMethod) => true;

        public override Task<SqlAuthenticationToken> AcquireTokenAsync(
            SqlAuthenticationParameters parameters) => throw new NotSupportedException();
    }
}
