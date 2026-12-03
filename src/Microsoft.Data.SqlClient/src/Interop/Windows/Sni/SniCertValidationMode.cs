// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

namespace Interop.Windows.Sni
{
    /// <summary>
    /// How native SNI validated the server certificate, as reported in
    /// <see cref="SniCertValidationInfo.dwValidationMode"/>.
    /// </summary>
    internal enum SniCertValidationMode : uint
    {
        /// <summary>No handshake was started, or the mode was not yet determined.</summary>
        Unknown = 0,

        /// <summary>
        /// Certificate validation was not requested (for example, <c>TrustServerCertificate=true</c>).
        /// </summary>
        NotValidated = 1,

        /// <summary>Schannel validated the certificate as part of the handshake.</summary>
        SchannelAutomatic = 2,

        /// <summary>
        /// SNI built the certificate chain and applied the SSL chain policy itself (for example,
        /// when <c>HostNameInCertificate</c> is specified).
        /// </summary>
        ChainPolicy = 3,

        /// <summary>
        /// SNI compared the presented certificate with the certificate specified by
        /// <c>ServerCertificate</c>.
        /// </summary>
        PinnedCertificate = 4,
    }
}
