// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.InteropServices;
using Microsoft.Identity.Client;

namespace Microsoft.Data.SqlClient;

/// <summary>
/// Cross-platform broker plumbing for <see cref="ActiveDirectoryAuthenticationProvider"/>. The
/// other parts of the partial class live in <c>ActiveDirectoryAuthenticationProvider.cs</c> and
/// <c>ActiveDirectoryAuthenticationProvider.Windows.cs</c>.
/// </summary>
/// <remarks>
/// Broker authentication is enabled only on Windows and macOS. Linux retains the non-broker
/// authentication path.
/// </remarks>
public sealed partial class ActiveDirectoryAuthenticationProvider
{
    private static readonly BrokerOptions.OperatingSystems s_brokerOperatingSystem =
        DetectBrokerOperatingSystem();

    /// <summary>
    /// The <see cref="BrokerOptions.OperatingSystems"/> flag supported by the current runtime, or
    /// <see cref="BrokerOptions.OperatingSystems.None"/> when brokered authentication is not
    /// available. Exposed as <c>internal</c> for tests.
    /// </summary>
    internal static BrokerOptions.OperatingSystems SupportedBrokerOperatingSystem =>
        s_brokerOperatingSystem;

    /// <summary>
    /// Whether this provider instance will actually enable the broker: it must be opted in (see
    /// <see cref="UseWamBroker"/>) and running on a platform where the broker is available.
    /// Exposed as <c>internal</c> for tests.
    /// </summary>
    internal bool IsBrokerEnabledOnCurrentPlatform =>
        _useWamBroker && s_brokerOperatingSystem != BrokerOptions.OperatingSystems.None;

    /// <summary>
    /// Resolves the MSAL redirect URI for this provider instance.
    /// </summary>
    /// <param name="authenticationMethod">
    /// The authentication method being attempted, used to describe failures.
    /// </param>
    /// <remarks>
    /// Each broker uses a different redirect URI scheme, and the Entra ID app registration for the
    /// configured client id must list the URI selected here.
    /// </remarks>
    /// <exception cref="Extensions.Azure.AuthenticationException">
    /// The host is a bundled macOS application using SqlClient's first-party application id. Such
    /// applications need a redirect URI derived from their own bundle identifier, which can only
    /// be registered on an app registration the caller controls.
    /// </exception>
    internal string GetRedirectUri(SqlAuthenticationMethod authenticationMethod)
    {
        if (IsBrokerEnabledOnCurrentPlatform)
        {
            switch (s_brokerOperatingSystem)
            {
                case BrokerOptions.OperatingSystems.Windows:
                    return s_wamBrokerRedirectUriPrefix + _applicationClientId;

                case BrokerOptions.OperatingSystems.OSX:
                    return GetMacBrokerRedirectUri(
                        authenticationMethod, Interop.CoreFoundation.GetMainBundleIdentifier());
            }
        }

        #if NETFRAMEWORK
        // .NET Framework falls back to the embedded WebView, which uses the native client
        // redirect URI rather than a loopback address.
        return s_nativeClientRedirectUri;
        #else
        return s_systemBrowserRedirectUri;
        #endif
    }

    /// <summary>
    /// Resolves the redirect URI expected by the macOS broker for the current host process.
    /// </summary>
    /// <remarks>
    /// The macOS broker keys the redirect URI off the host application rather than the client id.
    /// A bundled application must use <c>msauth.[bundle_id]://auth</c>, while a loose executable
    /// or script uses the fixed <c>msauth.com.msauth.unsignedapp://auth</c> URI. Because a bundle
    /// identifier is specific to the calling application, it can never be registered on SqlClient's
    /// first-party app registration, so that combination is rejected with an actionable error.
    /// </remarks>
    internal string GetMacBrokerRedirectUri(
        SqlAuthenticationMethod authenticationMethod, string? bundleIdentifier)
    {
        if (bundleIdentifier is null)
        {
            return s_macUnsignedAppRedirectUri;
        }

        // Device code flow never reaches the broker: MSAL's DeviceCodeRequest has no broker
        // strategy, and the user completes sign-in on a separate device. Rejecting it here would
        // remove the one interactive flow a bundled application can still use with the built-in
        // application id, so fall back to a redirect URI that is registered on it.
        if (_applicationClientId == s_sqlClientApplicationId)
        {
            if (authenticationMethod == SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow)
            {
                return s_macUnsignedAppRedirectUri;
            }

            throw new Extensions.Azure.AuthenticationException(
                authenticationMethod,
                $"The macOS authentication broker requires the redirect URI " +
                $"'{s_macBrokerRedirectUriPrefix}{bundleIdentifier}{s_macBrokerRedirectUriSuffix}' for bundled applications, " +
                $"which cannot be registered on SqlClient's built-in application id. Register that redirect URI on your " +
                $"own Entra ID application and supply its client id via " +
                $"{nameof(ActiveDirectoryAuthenticationProviderOptions)}.{nameof(ActiveDirectoryAuthenticationProviderOptions.ApplicationClientId)}, " +
                $"or use {nameof(SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow)} instead.");
        }

        return s_macBrokerRedirectUriPrefix + bundleIdentifier + s_macBrokerRedirectUriSuffix;
    }

    private static BrokerOptions.OperatingSystems DetectBrokerOperatingSystem()
    {
        // Microsoft.Identity.Client.NativeInterop ships msalruntime for win-x86, win-x64 and
        // win-arm64, so every Windows architecture we support is covered.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return BrokerOptions.OperatingSystems.Windows;
        }

        // osx-x64 and osx-arm64 binaries both ship, and the broker itself is provided by the
        // Company Portal app rather than a native dependency of our own.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return BrokerOptions.OperatingSystems.OSX;
        }

        return BrokerOptions.OperatingSystems.None;
    }
}
