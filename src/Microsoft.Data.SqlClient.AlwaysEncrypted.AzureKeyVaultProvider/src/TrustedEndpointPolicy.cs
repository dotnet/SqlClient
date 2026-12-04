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
    internal sealed class TrustedEndpointPolicy
    {
        private static readonly IdnMapping s_idn = new() { UseStd3AsciiRules = true };
        internal static readonly TrustedEndpointPolicy AzureDomains =
            new(Constants.AzureKeyVaultPublicDomainNames);

        private readonly List<(string ExactHost, string DnsSuffix)> _rules = new();

        internal TrustedEndpointPolicy(string[] entries)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i];
                bool subdomainsOnly = entry[0] == '.';
                string host = NormalizeHost(subdomainsOnly ? entry.Substring(1) : entry, out bool ip);
                if (host == null || (subdomainsOnly && ip))
                {
                    SqlClientEventSource.Log.TryTraceEvent(
                        "Ignoring unusable trusted endpoint at index {0}; expected a host, not a URL or host:port.", i);
                    continue;
                }

                _rules.Add((subdomainsOnly ? null : host, ip ? null : "." + host));
            }
        }

        internal bool Allows(Uri uri)
        {
            string host = NormalizeHost(uri.HostNameType == UriHostNameType.IPv6
                ? uri.DnsSafeHost : uri.Host, out bool ip);
            if (host == null || !Matches(host, ip))
            {
                return false;
            }
            if (uri.Scheme != Uri.UriSchemeHttps && AzureDomains.Matches(host, ip))
            {
                SqlClientEventSource.Log.TryTraceEvent("Built-in Azure key domains require HTTPS.");
                return false;
            }
            return true;
        }

        public override string ToString() =>
            string.Join(", ", _rules.Select(rule => rule.ExactHost ?? rule.DnsSuffix));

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

        private static string NormalizeHost(string host, out bool ip)
        {
            ip = false;
            if (host.IndexOf(':') >= 0)
            {
                // IPAddress.TryParse also accepts a port after a bracketed IPv6 address.
                if ((host[0] == '[' && host[host.Length - 1] != ']') || host.IndexOf('%') >= 0
                    || !IPAddress.TryParse(host, out IPAddress address))
                {
                    return null;
                }
                ip = true;
                return address.ToString();
            }

            try
            {
                string ascii = s_idn.GetAscii(host);
                // Verify existing punycode labels too; GetAscii alone may pass ASCII through.
                if (ascii.IndexOf("xn--", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    s_idn.GetUnicode(ascii);
                }
                if (ascii.EndsWith(".", StringComparison.Ordinal))
                {
                    ascii = ascii.Substring(0, ascii.Length - 1);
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
