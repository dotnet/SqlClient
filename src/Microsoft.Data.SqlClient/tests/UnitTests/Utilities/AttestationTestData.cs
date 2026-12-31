// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>Builds small attestation frames without allocating from their declared lengths.</summary>
    internal static class AttestationTestData
    {
        /// <summary>Writes a length field into an existing test frame.</summary>
        /// <param name="payload">The frame to modify.</param>
        /// <param name="offset">The length field's byte offset.</param>
        /// <param name="value">The declared length, independent of the frame's actual size.</param>
        internal static void WriteLength(byte[] payload, int offset, int value) =>
            BitConverter.GetBytes(value).CopyTo(payload, offset);

        /// <summary>Builds a structurally valid report with a short, synthetic signature.</summary>
        /// <returns>A report package for parser tests, not cryptographic verification.</returns>
        internal static byte[] Report()
        {
            byte[] payload = new byte[EnclaveReportPackageHeader.SizeInPayload + EnclaveReport.SizeInPayload + 3];
            WriteLength(payload, 0, payload.Length);
            WriteLength(payload, 4, 1);
            WriteLength(payload, 8, 1);
            WriteLength(payload, 12, EnclaveReport.SizeInPayload);
            WriteLength(payload, 16, 3);
            WriteLength(payload, 24, EnclaveReport.SizeInPayload);
            WriteLength(payload, 28, 1);
            return payload;
        }

        /// <summary>Builds a response using only the supplied component bytes.</summary>
        /// <param name="protocol">The provider's response format.</param>
        /// <param name="key">The enclave key blob.</param>
        /// <param name="signature">The key signature.</param>
        /// <param name="healthReport">The certificate bytes, required only for HGS.</param>
        /// <returns>A small response with consistent component lengths.</returns>
        internal static byte[] Response(SqlConnectionAttestationProtocol protocol, byte[] key, byte[] signature, byte[] healthReport = null!)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(0);
            if (protocol != SqlConnectionAttestationProtocol.None)
            {
                writer.Write(3);
                writer.Write(protocol == SqlConnectionAttestationProtocol.HGS ? healthReport.Length : 5);
                writer.Write(protocol == SqlConnectionAttestationProtocol.HGS ? Report().Length : (int)EnclaveType.Vbs);
                writer.Write(new byte[] { 1, 2, 3 });
                writer.Write(protocol == SqlConnectionAttestationProtocol.HGS ? healthReport : new byte[] { 116, 111, 107, 101, 110 });
                if (protocol == SqlConnectionAttestationProtocol.HGS)
                {
                    writer.Write(Report());
                }
            }

            writer.Write(sizeof(long) + 2 * sizeof(int) + key.Length + signature.Length);
            writer.Write(42L);
            writer.Write(key.Length);
            writer.Write(signature.Length);
            writer.Write(key);
            writer.Write(signature);
            byte[] response = stream.ToArray();
            if (protocol != SqlConnectionAttestationProtocol.None)
            {
                WriteLength(response, 0, response.Length);
            }
            return response;
        }

        /// <summary>Isolates provider tests from the process-wide session cache.</summary>
        /// <returns>Parameters with a unique server name.</returns>
        internal static EnclaveSessionParameters SessionParameters() =>
            new EnclaveSessionParameters(Guid.NewGuid().ToString(), "https://attest.unit.test", "db", SqlConnectionAttestationProtocol.None);

#if NET
        /// <summary>Checks rejection without a component-sized allocation, using a bounded 1 MiB declaration.</summary>
        /// <typeparam name="TException">The provider's expected parse error type.</typeparam>
        /// <param name="action">The parser invocation to measure on the current thread.</param>
        internal static void AssertRejectedWithoutLargeAllocation<TException>(Action action) where TException : Exception
        {
            // Exclude one-time initialization from the allocation measurement.
            Assert.IsAssignableFrom<TException>(Record.Exception(action));

            long before = GC.GetAllocatedBytesForCurrentThread();
            Exception exception = Record.Exception(action);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.IsAssignableFrom<TException>(exception);
            Assert.True(allocated < 64 * 1024, $"Malformed response allocated {allocated} bytes.");
        }
#endif
    }
}
