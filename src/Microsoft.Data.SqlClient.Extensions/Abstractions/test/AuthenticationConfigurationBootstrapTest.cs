// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Configuration;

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

    /// <summary>
    /// Provider lookup propagates the bootstrap timeout rather than returning partial state.
    /// </summary>
    [Fact]
    public void GetProvider_BootstrapWaitTimeout_ThrowsTimeoutException()
    {
        // Arrange: hold the bootstrap owner until the second caller reaches its short test limit.
        var registry = new SqlAuthenticationProviderRegistry();
        TimeSpan timeout = TimeSpan.FromMilliseconds(50);
        using var configurationEntered = new ManualResetEventSlim();
        using var continueConfiguration = new ManualResetEventSlim();
        Task bootstrap = Task.Run(() => registry.EnsureBootstrapped(_ =>
        {
            configurationEntered.Set();
            continueConfiguration.Wait();
            return new SqlClientAuthenticationProviderConfigurationSection();
        }));
        try
        {
            Assert.True(configurationEntered.Wait(TimeSpan.FromSeconds(5)));

            // Act
            Action lookup = () =>
                registry.GetProvider(SqlAuthenticationMethod.ActiveDirectoryDefault, timeout);

            // Assert: lookup must propagate the timeout instead of treating it as recoverable.
            TimeoutException exception = Assert.ThrowsAny<TimeoutException>(lookup);
            Assert.Equal(AuthenticationStrings.Format(
                "SQL_AuthenticationBootstrapTimeout", timeout.TotalSeconds), exception.Message);
        }
        finally
        {
            // Cleanup: let the owner finish even when the timeout assertion fails.
            continueConfiguration.Set();
            bootstrap.GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Provider lookup propagates interruption instead of returning partial registry state.
    /// </summary>
    [Fact]
    public void GetProvider_BootstrapWaitInterruption_ThrowsThreadInterruptedException()
    {
        // Arrange: pause bootstrap while a dedicated lookup thread waits for it.
        var registry = new SqlAuthenticationProviderRegistry();
        using var configurationEntered = new ManualResetEventSlim();
        using var continueConfiguration = new ManualResetEventSlim();
        using var lookupCompleted = new ManualResetEventSlim();
        Exception? lookupException = null;
        var bootstrap = new Thread(() => registry.EnsureBootstrapped(_ =>
        {
            configurationEntered.Set();
            continueConfiguration.Wait();
            return new SqlClientAuthenticationProviderConfigurationSection();
        }))
        {
            IsBackground = true
        };
        Thread? lookup = null;
        bootstrap.Start();
        try
        {
            Assert.True(configurationEntered.Wait(TimeSpan.FromSeconds(5)),
                "Bootstrap did not reach configuration.");
            lookup = new Thread(() =>
            {
                try
                {
                    registry.GetProvider(
                        SqlAuthenticationMethod.ActiveDirectoryDefault,
                        TimeSpan.FromSeconds(30));
                }
                catch (Exception exception)
                {
                    lookupException = exception;
                }
                finally
                {
                    lookupCompleted.Set();
                }
            })
            {
                IsBackground = true
            };

            // Act: interrupt only after the lookup thread blocks on the bootstrap monitor.
            lookup.Start();
            Assert.True(SpinWait.SpinUntil(
                () => (lookup.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5)), "Lookup did not wait for bootstrap.");
            lookup.Interrupt();
            Assert.True(lookupCompleted.Wait(TimeSpan.FromSeconds(5)),
                "Interrupted lookup did not complete.");

            // Assert: interruption escapes instead of falling through to a partial lookup.
            Assert.IsType<ThreadInterruptedException>(lookupException);
        }
        finally
        {
            // Cleanup: release bootstrap and join both threads on every test outcome.
            continueConfiguration.Set();
            Assert.True(bootstrap.Join(TimeSpan.FromSeconds(5)),
                "Bootstrap did not complete after release.");
            if (lookup is not null)
            {
                Assert.True(lookup.Join(TimeSpan.FromSeconds(5)),
                    "Lookup did not complete after interruption.");
            }
        }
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
