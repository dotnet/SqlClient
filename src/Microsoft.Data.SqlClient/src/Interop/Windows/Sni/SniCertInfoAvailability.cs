// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

namespace Interop.Windows.Sni
{
    /// <summary>
    /// Availability flags reported in <see cref="SniCertValidationInfo.dwAvailable"/>. A field of
    /// <see cref="SniCertValidationInfo"/> is meaningful only when its flag is set; a zero value in a
    /// field whose flag is clear means "not evaluated", never "evaluated with no errors".
    /// </summary>
    [Flags]
    internal enum SniCertInfoAvailability : uint
    {
        /// <summary>Nothing was captured.</summary>
        None = 0x0,

        /// <summary>A client TLS handshake was started on the connection.</summary>
        AttemptStarted = 0x1,

        /// <summary><see cref="SniCertValidationInfo.dwProtocol"/> is valid.</summary>
        Protocol = 0x2,

        /// <summary>
        /// The leaf certificate presented by the server was captured and can be read with
        /// <c>SNIGetServerCertificateWrapper</c>.
        /// </summary>
        Certificate = 0x4,

        /// <summary>
        /// <see cref="SniCertValidationInfo.dwValidationErrors"/> is valid: certificate validation was
        /// evaluated.
        /// </summary>
        ValidationErrors = 0x8,

        /// <summary>
        /// <see cref="SniCertValidationInfo.dwChainStatus"/> is valid: a chain status was obtained.
        /// </summary>
        ChainStatus = 0x10,

        /// <summary>The handshake, including the validation performed by SNI, succeeded.</summary>
        HandshakeCompleted = 0x20,

        /// <summary>
        /// <see cref="SniCertValidationInfo.dwChainStatus"/> reflects only a leaf validity-period check
        /// for a pinned certificate; no chain was built, so the chain status is not reported.
        /// </summary>
        ChainStatusLeafTimeOnly = 0x40,

        /// <summary><see cref="SniCertValidationInfo.dwCipherSuite"/> is valid.</summary>
        CipherSuite = 0x80,
    }
}
