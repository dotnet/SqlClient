// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// <Snippet_ConfigureMacBrokerRedirectUri>
using Microsoft.Data.SqlClient;

namespace CustomAuthenticationProviderExamples
{
    /// <summary>Configures broker authentication for a bundled macOS application.</summary>
    public static class MacBrokerAuthentication
    {
        /// <summary>Registers a provider using the host application's registered redirect URI.</summary>
        /// <param name="applicationClientId">The client ID of the host's Entra application registration.</param>
        public static void Register(string applicationClientId)
        {
            // Replace the bundle identifier with the host's CFBundleIdentifier, and register
            // this exact URI under Mobile and desktop applications in Entra.
            var provider = new ActiveDirectoryAuthenticationProvider(
                new ActiveDirectoryAuthenticationProviderOptions
                {
                    ApplicationClientId = applicationClientId,
                    UseWamBroker = true,
                    RedirectUri = "msauth.com.contoso.sqlclient://auth",
                });

            SqlAuthenticationProvider.SetProvider(
                SqlAuthenticationMethod.ActiveDirectoryInteractive, provider);
        }
    }
}
// </Snippet_ConfigureMacBrokerRedirectUri>
