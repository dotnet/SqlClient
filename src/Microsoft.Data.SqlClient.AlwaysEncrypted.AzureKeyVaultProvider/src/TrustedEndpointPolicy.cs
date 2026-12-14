// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider
{
    /// <summary>
    /// Checks key URI hosts against the DNS names and IP addresses trusted by one provider.
    /// Normalization is for comparison only; the URI used for key operations is not rewritten.
    /// </summary>
    internal sealed class TrustedEndpointPolicy
    {
        /// <summary>Specifies which hosts a normalized rule can match.</summary>
        private enum MatchType
        {
            ExactOnly,
            SubdomainsOnly,
            ExactAndSubdomains
        }

        /// <summary>Maps Unicode DNS labels to ASCII using standard hostname syntax.</summary>
        private static readonly IdnMapping s_idn = new() { UseStd3AsciiRules = true };

        /// <summary>
        /// The default allowlist. Also identifies hosts that require HTTPS under a custom policy.
        /// </summary>
        internal static readonly TrustedEndpointPolicy s_azureDomains =
            new(Constants.AzureKeyVaultPublicDomainNames);

        /// <summary>
        /// Normalized hosts and their match types, in configuration order. Populated only during
        /// construction; DNS hosts are stored without a leading or trailing dot.
        /// </summary>
        private readonly List<(string Host, MatchType Type)> _rules = new();

        /// <summary>Builds a snapshot of the usable host rules in configuration order.</summary>
        /// <param name="entries">Host entries already checked for null or whitespace.</param>
        internal TrustedEndpointPolicy(string[] entries)
        {
            int index = 0;
            foreach (string entry in entries)
            {
                bool subdomainsOnly = entry[0] == '.';
                if (NormalizeHost(entry, subdomainsOnly ? 1 : 0) is { } host
                    && !(subdomainsOnly && host.IsIpAddress))
                {
                    MatchType type = host.IsIpAddress ? MatchType.ExactOnly
                        : subdomainsOnly ? MatchType.SubdomainsOnly : MatchType.ExactAndSubdomains;
                    _rules.Add((host.Host, type));
                }
                else
                {
                    // Report the position rather than logging potentially sensitive configuration.
                    SqlClientEventSource.Log.TryTraceEvent(
                        "Ignoring unusable trusted endpoint at index {0}; expected a host, " +
                        "not a URL or host:port.", index);
                }
                index++;
            }
        }

        /// <summary>Checks host membership and the HTTPS requirement for Azure domains.</summary>
        /// <param name="uri">The absolute key URI being validated.</param>
        /// <returns>True if the host is trusted and any Azure HTTPS requirement is met.</returns>
        internal bool Allows(Uri uri)
        {
            string uriHost = uri.HostNameType == UriHostNameType.IPv6 ? uri.DnsSafeHost : uri.Host;
            if (NormalizeHost(uriHost, 0) is not { } host || !Matches(host))
            {
                return false;
            }
            // A custom allowlist replaces the defaults but cannot waive HTTPS for an Azure host.
            if (uri.Scheme != Uri.UriSchemeHttps && s_azureDomains.Matches(host))
            {
                SqlClientEventSource.Log.TryTraceEvent("Built-in Azure key domains require HTTPS.");
                return false;
            }
            return true;
        }

        /// <summary>Describes the effective allowlist for key path validation errors.</summary>
        /// <returns>Usable host entries, in configuration order, separated by commas.</returns>
        public override string ToString()
        {
            var builder = new StringBuilder();
            foreach (var rule in _rules)
            {
                if (builder.Length > 0)
                {
                    builder.Append(", ");
                }
                if (rule.Type == MatchType.SubdomainsOnly)
                {
                    builder.Append('.');
                }
                builder.Append(rule.Host);
            }
            return builder.ToString();
        }

        /// <summary>Matches DNS names on label boundaries and IP addresses exactly.</summary>
        /// <param name="candidate">The normalized DNS name or IP address to look up.</param>
        /// <returns>True if any configured rule includes the host.</returns>
        private bool Matches((string Host, bool IsIpAddress) candidate)
        {
            foreach (var rule in _rules)
            {
                if (rule.Type != MatchType.SubdomainsOnly
                    && candidate.Host.Equals(rule.Host, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Require a full DNS label before the suffix, not just more characters.
                int boundary = candidate.Host.Length - rule.Host.Length - 1;
                if (rule.Type != MatchType.ExactOnly && !candidate.IsIpAddress
                    && boundary > 0 && candidate.Host[boundary] == '.'
                    && candidate.Host.EndsWith(rule.Host, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Produces a common host representation for configuration and key URIs.</summary>
        /// <param name="host">A configured entry or the host from a parsed URI.</param>
        /// <param name="offset">One to skip a leading-dot subdomain marker; zero otherwise.</param>
        /// <returns>The host and its IP classification, or null if the host is unusable.</returns>
        private static (string Host, bool IsIpAddress)? NormalizeHost(string host, int offset)
        {
            if (host.IndexOf(':') >= 0)
            {
                // Only an entire IPv6 address is a host rule: no suffix, port, or zone identifier.
                // IPAddress.TryParse alone also accepts a port after a bracketed address.
                if (offset != 0 || (host[0] == '[' && host[host.Length - 1] != ']')
                    || host.IndexOf('%') >= 0
                    || !IPAddress.TryParse(host, out IPAddress address))
                {
                    return null;
                }
                return (address.ToString(), true);
            }

            try
            {
                int length = host.Length - offset;
                // IDN recognizes all four DNS label separators. Exclude one root separator from
                // the conversion, but do not turn repeated trailing separators into a valid name.
                if (length > 0 && host[host.Length - 1] is '.' or '\u3002' or '\uFF0E' or '\uFF61')
                {
                    length--;
                }
                if (length == 0)
                {
                    return null;
                }
                string ascii = s_idn.GetAscii(host, offset, length);
                // Verify existing punycode labels too; GetAscii alone may pass ASCII through.
                if (ascii.IndexOf("xn--", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    s_idn.GetUnicode(ascii);
                }
                if (ascii.Length == 0 || ascii.Length > 253
                    || ascii.EndsWith(".", StringComparison.Ordinal))
                {
                    return null;
                }
                if (IPAddress.TryParse(ascii, out IPAddress address))
                {
                    // Don't silently turn legacy DNS entries such as "1" into an IPv4 address.
                    return ascii == address.ToString() ? (ascii, true) : null;
                }
                return (ascii, false);
            }
            catch (ArgumentException)
            {
                // Invalid IDN or DNS labels are not usable allowlist entries or URI hosts.
                return null;
            }
        }
    }
}
