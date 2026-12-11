// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Identity.Client;

namespace Microsoft.Data.SqlClient.Extensions.Azure.Test;

/// <summary>
/// Verifies broker configuration, platform support, and redirect selection without signing in.
/// </summary>
[Collection(SqlAuthenticationProviderCollection.Name)]
public class WamBrokerTests
{
    // The SqlClient first-party application client id that is hard-coded in the provider.
    private const string SqlClientApplicationId = "2fd908ad-0664-4344-b9be-cd3e8b574c38";

    // MSAL's fixed Windows broker redirect URI prefix. Must match the constant in the provider.
    private const string BrokerRedirectUriPrefix = "ms-appx-web://microsoft.aad.brokerplugin/";

    // Redirect URI used by the .NET Framework embedded WebView.
    private const string NativeClientRedirectUri = "https://login.microsoftonline.com/common/oauth2/nativeclient";

    // Redirect URI the macOS broker expects from a non-bundled executable or script. Must match
    // the constant in the provider.
    private const string MacUnsignedAppRedirectUri = "msauth.com.msauth.unsignedapp://auth";

    // A fixed, deterministic stand-in for a caller-supplied application id. Hard-coded (instead
    // of Guid.NewGuid()) so test outcomes don't depend on RNG and so a single point asserts
    // that this value differs from the SqlClient first-party id.
    private const string TestCustomAppId = "11111111-2222-3333-4444-555555555555";

    // Reads the private _parentActivityOrWindowFunc field. Used to assert downstream effects
    // of SetParentActivityOrWindowFunc without triggering a live MSAL flow.
    private static Func<object>? GetParentActivityOrWindowFunc(ActiveDirectoryAuthenticationProvider provider)
    {
        FieldInfo? field = typeof(ActiveDirectoryAuthenticationProvider).GetField(
            "_parentActivityOrWindowFunc",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (Func<object>?)field!.GetValue(provider);
    }

    /// <summary>
    /// A <see langword="null"/> callback is treated as "clear any previously installed callback"
    /// and must not throw. This is a deliberate API contract change from the original
    /// <see cref="ArgumentNullException"/> behavior so callers can opt out without recreating
    /// the provider. Asserts the underlying field is reset to <see langword="null"/> so the
    /// provider's downstream consumer (MSAL parameters builder) sees the cleared state.
    /// </summary>
    [Fact]
    public void SetParentActivityOrWindowFunc_Null_ClearsCallback()
    {
        var provider = new ActiveDirectoryAuthenticationProvider();
        Func<object> first = () => IntPtr.Zero;
        provider.SetParentActivityOrWindowFunc(first);
        Assert.Same(first, GetParentActivityOrWindowFunc(provider));

        provider.SetParentActivityOrWindowFunc(null);
        Assert.Null(GetParentActivityOrWindowFunc(provider));
    }

    /// <summary>
    /// The constructor uses the SqlClient first-party application id, which always
    /// enables WAM broker mode regardless of any opt-in flag.
    /// </summary>
    [Fact]
    public void Ctor_ApplicationClientId_EnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(SqlClientApplicationId);
        Assert.Equal(SqlClientApplicationId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker,
            "Constructor with SqlClient first-party application id must enable WAM broker.");
    }

    /// <summary>
    /// The parameterless constructor uses the SqlClient first-party application id, which always
    /// enables WAM broker mode regardless of any opt-in flag.
    /// </summary>
    [Fact]
    public void Ctor_Default_EnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider();
        Assert.Equal(SqlClientApplicationId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker,
            "Default ctor must enable WAM broker (uses SqlClient first-party application id).");
    }

    /// <summary>A caller-supplied application id without explicit opt-in must NOT enable WAM broker.</summary>
    [Fact]
    public void Ctor_AppClientId_DefaultsUseWamBrokerToFalse()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(TestCustomAppId);

        Assert.Equal(TestCustomAppId, provider.ApplicationClientId);
        Assert.False(provider.UseWamBroker,
            "Custom application id without useWamBroker=true must keep WAM broker disabled.");
    }

    /// <summary>
    /// Mirrors the previous test for the <see cref="ActiveDirectoryAuthenticationProviderOptions"/>
    /// constructor: a caller (or app.config) that sets only <c>ApplicationClientId</c> and skips
    /// <c>UseWamBroker</c> must get the documented default of <see langword="false"/>. This is
    /// the contract the Abstractions authentication registry relies on when reflecting onto the
    /// Options ctor and only forwarding the properties that were explicitly configured.
    /// </summary>
    [Fact]
    public void Ctor_Options_AppClientIdOnly_DefaultsUseWamBrokerToFalse()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = TestCustomAppId,
                // UseWamBroker intentionally left at its default (false).
            });

        Assert.Equal(TestCustomAppId, provider.ApplicationClientId);
        Assert.False(provider.UseWamBroker,
            "Options ctor with ApplicationClientId set and UseWamBroker omitted must keep WAM broker disabled.");
    }

    /// <summary>
    /// Passing the SqlClient first-party application id to the single-string constructor must
    /// enable WAM broker. The first-party app id is hard-wired to the WAM broker redirect URI,
    /// so callers that opt into it explicitly should get the same behavior as the parameterless
    /// constructor.
    /// </summary>
    [Fact]
    public void Ctor_AppClientId_SqlClientId_EnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(SqlClientApplicationId);

        Assert.Equal(SqlClientApplicationId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker,
            "Single-string ctor with the SqlClient first-party id must enable WAM broker.");
    }

    /// <summary>A caller-supplied application id with explicit opt-in must enable WAM broker.</summary>
    [Fact]
    public void Ctor_AppClientId_UseWamBrokerTrue_EnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = TestCustomAppId,
                UseWamBroker = true,
            });

        Assert.Equal(TestCustomAppId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker,
            "Custom application id with UseWamBroker=true must enable WAM broker.");
    }

    /// <summary>A caller-supplied application id with explicit opt-out keeps WAM broker disabled.</summary>
    [Fact]
    public void Ctor_AppClientId_UseWamBrokerFalse_DisablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = TestCustomAppId,
                UseWamBroker = false,
            });

        Assert.Equal(TestCustomAppId, provider.ApplicationClientId);
        Assert.False(provider.UseWamBroker);
    }

    /// <summary>
    /// Even when the SqlClient first-party application id is passed explicitly with
    /// <c>UseWamBroker=false</c>, WAM broker mode must remain enabled because the first-party
    /// app id is hard-wired to the WAM broker redirect URI. This guards the OR-condition in
    /// the provider's constructor.
    /// </summary>
    [Fact]
    public void Ctor_SqlClientAppIdExplicit_UseWamBrokerFalse_StillEnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = SqlClientApplicationId,
                UseWamBroker = false,
            });

        Assert.Equal(SqlClientApplicationId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker,
            "SqlClient first-party application id must always enable WAM broker, regardless of the UseWamBroker option.");
    }

    /// <summary>
    /// Passing a device-code callback together with a custom application id and
    /// <c>UseWamBroker=true</c> via <see cref="ActiveDirectoryAuthenticationProvider.ProviderOptions"/>
    /// must enable WAM broker mode.
    /// </summary>
    [Fact]
    public void Ctor_WithDeviceCodeCallback_UseWamBrokerTrue_EnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                DeviceCodeFlowCallback = static _ => Task.CompletedTask,
                ApplicationClientId = TestCustomAppId,
                UseWamBroker = true,
            });

        Assert.Equal(TestCustomAppId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker);
    }

    /// <summary>
    /// The two-arg device-code constructor (deviceCodeCallback, applicationClientId) must default
    /// <c>useWamBroker</c> to <see langword="false"/> for caller-supplied application ids.
    /// </summary>
    [Fact]
    public void Ctor_WithDeviceCodeCallback_AppClientIdOnly_DefaultsUseWamBrokerToFalse()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            deviceCodeFlowCallbackMethod: static _ => Task.CompletedTask,
            applicationClientId: TestCustomAppId);

        Assert.False(provider.UseWamBroker);
        Assert.NotEqual(SqlClientApplicationId, provider.ApplicationClientId);
    }

    /// <summary>
    /// When the device-code callback constructor is invoked without an application id, the
    /// provider falls back to the SqlClient first-party id and must enable WAM broker.
    /// </summary>
    [Fact]
    public void Ctor_WithDeviceCodeCallback_NoAppClientId_EnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            deviceCodeFlowCallbackMethod: static _ => Task.CompletedTask);

        Assert.True(provider.UseWamBroker);
        Assert.Equal(SqlClientApplicationId, provider.ApplicationClientId);
    }

    /// <summary>
    /// The <see cref="ActiveDirectoryAuthenticationProvider.ProviderOptions"/>-based constructor
    /// is the recommended overload for new code. It must honor <see cref="ActiveDirectoryAuthenticationProvider.ProviderOptions.UseWamBroker"/>
    /// the same way the positional-argument overloads do.
    /// </summary>
    [Fact]
    public void Ctor_Options_CustomAppId_UseWamBrokerTrue_EnablesWamBroker()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = TestCustomAppId,
                UseWamBroker = true,
            });

        Assert.Equal(TestCustomAppId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker);
    }

    /// <summary>
    /// Options with <c>ApplicationClientId = null</c> falls back to the SqlClient first-party
    /// id, which always enables WAM broker, regardless of <c>UseWamBroker</c>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ctor_Options_NullAppId_AlwaysEnablesWamBroker(bool useWamBroker)
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = null,
                UseWamBroker = useWamBroker,
            });

        Assert.Equal(SqlClientApplicationId, provider.ApplicationClientId);
        Assert.True(provider.UseWamBroker);
    }

    /// <summary>
    /// The Options-based constructor must reject a <see langword="null"/> options instance with
    /// <see cref="ArgumentNullException"/> so misuse fails fast at construction.
    /// </summary>
    [Fact]
    public void Ctor_Options_Null_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => new ActiveDirectoryAuthenticationProvider((ActiveDirectoryAuthenticationProviderOptions)null!));
    }

    /// <summary>
    /// Registering an instance via <see cref="SqlAuthenticationProvider.SetProvider"/> must not
    /// wrap or replace the instance, so its WAM broker setting survives registration.
    /// </summary>
    /// <remarks>
    /// Provider registration mutates global state shared across this test class collection
    /// (and any other test that depends on the default provider being installed). Save and
    /// restore the original provider in a finally block to keep cross-test isolation.
    /// </remarks>
    [Fact]
    public void Ctor_RegisteredAsProvider_PreservesUseWamBrokerSetting()
    {
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = TestCustomAppId,
                UseWamBroker = true,
            });

        SqlAuthenticationProvider? original =
            SqlAuthenticationProvider.GetProvider(SqlAuthenticationMethod.ActiveDirectoryInteractive);
        try
        {
            SqlAuthenticationProvider.SetProvider(SqlAuthenticationMethod.ActiveDirectoryInteractive, provider);

            var retrieved = SqlAuthenticationProvider.GetProvider(SqlAuthenticationMethod.ActiveDirectoryInteractive)
                as ActiveDirectoryAuthenticationProvider;
            Assert.NotNull(retrieved);
            Assert.Same(provider, retrieved);
            Assert.Equal(TestCustomAppId, retrieved!.ApplicationClientId);
            Assert.True(retrieved.UseWamBroker);
        }
        finally
        {
            if (original is not null)
            {
                SqlAuthenticationProvider.SetProvider(SqlAuthenticationMethod.ActiveDirectoryInteractive, original);
            }
        }
    }

    /// <summary>
    /// The broker is supported only on Windows and macOS, regardless of native Linux libraries.
    /// </summary>
    [Fact]
    public void DetectBrokerOperatingSystem_MatchesCurrentPlatform()
    {
        // Act
        BrokerOptions.OperatingSystems actual =
            ActiveDirectoryAuthenticationProvider.BrokerOperatingSystem;

        // Assert
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.Equal(BrokerOptions.OperatingSystems.Windows, actual);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // Microsoft.Identity.Client.NativeInterop ships both osx-x64 and osx-arm64 binaries,
            // so the broker is available on every macOS host.
            Assert.Equal(BrokerOptions.OperatingSystems.OSX, actual);
        }
        else
        {
            Assert.Equal(BrokerOptions.OperatingSystems.None, actual);
        }
    }

    /// <summary>
    /// The detected broker operating system must be a single flag that MSAL will accept, never a
    /// combination. Guards against a future edit that ORs multiple platforms together.
    /// </summary>
    [Fact]
    public void SupportedBrokerOperatingSystem_IsASingleFlag()
    {
        BrokerOptions.OperatingSystems actual =
            ActiveDirectoryAuthenticationProvider.BrokerOperatingSystem;

        Assert.Contains(actual, new[]
        {
            BrokerOptions.OperatingSystems.Linux,
            BrokerOptions.OperatingSystems.None,
            BrokerOptions.OperatingSystems.Windows,
            BrokerOptions.OperatingSystems.OSX,
        });
    }

    /// <summary>
    /// Platform support is independent of the application registration and its broker opt-in.
    /// </summary>
    [Theory]
    [InlineData(SqlClientApplicationId, false)]
    [InlineData(SqlClientApplicationId, true)]
    [InlineData(TestCustomAppId, false)]
    [InlineData(TestCustomAppId, true)]
    public void IsBrokerSupportedOnCurrentPlatform_ProviderOptions_DependsOnlyOnOperatingSystem(
        string applicationClientId, bool useWamBroker)
    {
        // Arrange
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = applicationClientId,
                UseWamBroker = useWamBroker,
            });

        // Act
        bool actual = provider.IsBrokerSupportedOnCurrentPlatform;

        // Assert
        Assert.Equal(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                || RuntimeInformation.IsOSPlatform(OSPlatform.OSX),
            actual);
    }

    /// <summary>
    /// Covers registration, opt-in, and authentication-method combinations on the running OS.
    /// macOS test hosts are unbundled; bundle mapping is exercised independently below.
    /// </summary>
    public static TheoryData<string, bool, SqlAuthenticationMethod, string> RedirectUriData
    {
        get
        {
            var data = new TheoryData<string, bool, SqlAuthenticationMethod, string>();
            foreach (string applicationClientId in
                new[] { SqlClientApplicationId, TestCustomAppId })
            {
                foreach (bool useWamBroker in new[] { false, true })
                {
                    // First-party registrations always request the broker, regardless of opt-in.
                    bool brokerRequested =
                        applicationClientId == SqlClientApplicationId || useWamBroker;
                    string expected = NonBrokerRedirectUri;
                    if (brokerRequested && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        expected = BrokerRedirectUriPrefix + applicationClientId;
                    }
                    else if (brokerRequested && RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                    {
                        expected = MacUnsignedAppRedirectUri;
                    }

                    foreach (SqlAuthenticationMethod method in
                        Enum.GetValues(typeof(SqlAuthenticationMethod)))
                    {
                        data.Add(applicationClientId, useWamBroker, method, expected);
                    }
                }
            }

            return data;
        }
    }

    /// <summary>
    /// Redirect selection honors both platform support and opt-in. Linux always falls back,
    /// while Windows uses the client id and macOS uses the unbundled test host's identity.
    /// </summary>
    [Theory]
    [MemberData(nameof(RedirectUriData))]
    public void GetRedirectUri_ProviderOptions_UsesExpectedPlatformRedirectUri(
        string applicationClientId, bool useWamBroker,
        SqlAuthenticationMethod authenticationMethod, string expected)
    {
        // Arrange
        var provider = new ActiveDirectoryAuthenticationProvider(
            new ActiveDirectoryAuthenticationProviderOptions
            {
                ApplicationClientId = applicationClientId,
                UseWamBroker = useWamBroker,
            });

        // Act
        string actual = provider.GetRedirectUri(authenticationMethod);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Supplies bundle mappings independently of the test host OS or its bundle identity.
    /// </summary>
    public static TheoryData<string, string?, SqlAuthenticationMethod, string> MacRedirectUriData
    {
        get
        {
            var data = new TheoryData<string, string?, SqlAuthenticationMethod, string>();
            foreach (SqlAuthenticationMethod method in
                Enum.GetValues(typeof(SqlAuthenticationMethod)))
            {
                data.Add(SqlClientApplicationId, null, method, MacUnsignedAppRedirectUri);
                data.Add(TestCustomAppId, null, method, MacUnsignedAppRedirectUri);
                data.Add(TestCustomAppId, "com.contoso.sqlclient", method,
                    "msauth.com.contoso.sqlclient://auth");
            }

            data.Add(SqlClientApplicationId, "com.contoso.sqlclient",
                SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow, MacUnsignedAppRedirectUri);
            return data;
        }
    }

    /// <summary>
    /// Custom registrations use bundle-derived URIs. Unbundled hosts and first-party device-code
    /// authentication use the fixed unsigned-app URI.
    /// </summary>
    [Theory]
    [MemberData(nameof(MacRedirectUriData))]
    public void GetMacBrokerRedirectUri_HostIdentity_UsesExpectedRedirectUri(
        string applicationClientId, string? bundleIdentifier,
        SqlAuthenticationMethod authenticationMethod, string expected)
    {
        // Arrange
        var provider = new ActiveDirectoryAuthenticationProvider(applicationClientId);

        // Act
        string actual = provider.GetMacBrokerRedirectUri(authenticationMethod, bundleIdentifier);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Supplies methods that cannot use a bundled host's identity with the built-in registration.
    /// </summary>
    public static TheoryData<SqlAuthenticationMethod> BundledFirstPartyMethods
    {
        get
        {
            var data = new TheoryData<SqlAuthenticationMethod>();
            foreach (SqlAuthenticationMethod method in
                Enum.GetValues(typeof(SqlAuthenticationMethod)))
            {
                if (method != SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow)
                {
                    data.Add(method);
                }
            }

            return data;
        }
    }

    /// <summary>
    /// Bundled hosts cannot register their own broker identity on SqlClient's built-in app.
    /// The resource-backed error preserves the method, required URI, and recovery guidance.
    /// </summary>
    [Theory]
    [MemberData(nameof(BundledFirstPartyMethods))]
    public void GetMacBrokerRedirectUri_BuiltInAppIdAndBundle_ThrowsActionableError(
        SqlAuthenticationMethod authenticationMethod)
    {
        // Arrange
        var provider = new ActiveDirectoryAuthenticationProvider();

        // Act
        AuthenticationException exception = Assert.Throws<AuthenticationException>(
            () => provider.GetMacBrokerRedirectUri(
                authenticationMethod, "com.contoso.sqlclient"));

        // Assert
        Assert.Equal(authenticationMethod, exception.Method);
        Assert.Contains("msauth.com.contoso.sqlclient://auth", exception.Message);
        Assert.Contains("ActiveDirectoryAuthenticationProviderOptions.ApplicationClientId",
            exception.Message);
        Assert.Contains("ActiveDirectoryDeviceCodeFlow", exception.Message);
    }

    /// <summary>
    /// The two-argument AuthenticationException constructor must carry the authentication method
    /// on the exception, not just interpolate it into the message. ADP.CreateSqlException
    /// surfaces Method as SqlError.Procedure, and AcquireTokenAsync no longer re-wraps
    /// AuthenticationException, so this is the only thing keeping Procedure from reading
    /// "NotSpecified".
    /// </summary>
    [Fact]
    public void AuthenticationException_TwoArgumentConstructor_PreservesMethod()
    {
        var exception = new AuthenticationException(
            SqlAuthenticationMethod.ActiveDirectoryInteractive,
            "test message");

        Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryInteractive, exception.Method);
        Assert.False(exception.ShouldRetry);
        Assert.Equal(0, exception.RetryPeriod);
        Assert.Contains("test message", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Gets the fallback redirect URI for the target framework's browser implementation.
    /// </summary>
    private static string NonBrokerRedirectUri =>
        #if NETFRAMEWORK
        NativeClientRedirectUri;
        #else
        "http://localhost";
        #endif
}
