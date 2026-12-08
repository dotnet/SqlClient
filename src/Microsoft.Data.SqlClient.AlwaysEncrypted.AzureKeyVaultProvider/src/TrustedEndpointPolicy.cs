// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider
{
    /// <summary>
    /// Checks key URI hosts against the DNS names and IP addresses trusted by one provider.
    /// Normalization is for comparison only; the URI used for key operations is not rewritten.
    /// </summary>
    internal sealed class TrustedEndpointPolicy
    {
        /// <summary>Maps Unicode DNS labels to ASCII using standard hostname syntax.</summary>
        private static readonly IdnMapping s_idn = new() { UseStd3AsciiRules = true };

        /// <summary>
        /// The default allowlist. Also identifies hosts that require HTTPS under a custom policy.
        /// </summary>
        internal static readonly TrustedEndpointPolicy s_azureDomains =
            new(Constants.AzureKeyVaultPublicDomainNames);

        /// <summary>
        /// Normalized rules, populated only during construction. A null exact host excludes the
        /// apex; a null suffix disables subdomain matching. DNS suffixes include the leading dot
        /// so matches must start at a label boundary.
        /// </summary>
        private readonly List<(string ExactHost, string DnsSuffix)> _rules = new();

        /// <summary>Builds a snapshot of the usable host rules in configuration order.</summary>
        /// <param name="entries">Host entries already checked for null or whitespace.</param>
        internal TrustedEndpointPolicy(string[] entries)
        {
            int index = 0;
            foreach (string entry in entries)
            {
                bool subdomainsOnly = entry[0] == '.';
                string host = NormalizeHost(entry, subdomainsOnly ? 1 : 0, out bool ip);
                if (host == null || (subdomainsOnly && ip))
                {
                    // Report the position rather than logging potentially sensitive configuration.
                    SqlClientEventSource.Log.TryTraceEvent(
                        "Ignoring unusable trusted endpoint at index {0}; expected a host, " +
                        "not a URL or host:port.", index);
                }
                else
                {
                    _rules.Add((subdomainsOnly ? null : host, ip ? null : "." + host));
                }
                index++;
            }
        }

        /// <summary>Checks host membership and the HTTPS requirement for Azure domains.</summary>
        /// <param name="uri">The absolute key URI being validated.</param>
        /// <returns>True if the host is trusted and any Azure HTTPS requirement is met.</returns>
        internal bool Allows(Uri uri)
        {
            string host = NormalizeHost(uri.HostNameType == UriHostNameType.IPv6
                ? uri.DnsSafeHost : uri.Host, 0, out bool ip);
            if (host == null || !Matches(host, ip))
            {
                return false;
            }
            // A custom allowlist replaces the defaults but cannot waive HTTPS for an Azure host.
            if (uri.Scheme != Uri.UriSchemeHttps && s_azureDomains.Matches(host, ip))
            {
                SqlClientEventSource.Log.TryTraceEvent("Built-in Azure key domains require HTTPS.");
                return false;
            }
            return true;
        }

        /// <summary>Describes the effective allowlist for key path validation errors.</summary>
        /// <returns>Usable host entries, in configuration order, separated by commas.</returns>
        public override string ToString() =>
            string.Join(", ", _rules.Select(rule => rule.ExactHost ?? rule.DnsSuffix));

        /// <summary>Matches DNS names on label boundaries and IP addresses exactly.</summary>
        /// <param name="host">The normalized host, without a terminal DNS root dot.</param>
        /// <param name="ip">Whether the host is an IP address rather than a DNS name.</param>
        /// <returns>True if any configured rule includes the host.</returns>
        private bool Matches(string host, bool ip)
        {
            foreach (var rule in _rules)
            {
                if (host.Equals(rule.ExactHost, StringComparison.OrdinalIgnoreCase)
                    || (!ip && rule.DnsSuffix != null
                        && host.EndsWith(rule.DnsSuffix, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Produces a common host representation for configuration and key URIs.</summary>
        /// <param name="host">A configured entry or the host from a parsed URI.</param>
        /// <param name="offset">One to skip a leading-dot subdomain marker; zero otherwise.</param>
        /// <param name="ip">On success, whether the result represents an IP address.</param>
        /// <returns>An ASCII DNS name, a canonical IP address, or null if unusable.</returns>
        private static string NormalizeHost(string host, int offset, out bool ip)
        {
            ip = false;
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
                ip = true;
                return address.ToString();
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
                ip = IPAddress.TryParse(ascii, out IPAddress address);
                // Don't silently turn legacy DNS entries such as "1" into an IPv4 address.
                return ip && ascii != address.ToString() ? null : ascii;
            }
            catch (ArgumentException)
            {
                // Invalid IDN or DNS labels are not usable allowlist entries or URI hosts.
                return null;
            }
        }
    }
}
