// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient.ManagedSni;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.ManagedSni
{
    public class SniCommonCertificateTraceTest
    {
        [Fact]
        public void ValidateSslServerCertificate_ChainErrorTrace_FormatsTargetServerNameAndPolicyError()
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=my-sql-server.example.com", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

            var messages = new ConcurrentQueue<string>();
            using var listener = new SniTraceListener(messages);

            Guid connId = Guid.NewGuid();
            const string targetServer = "my-sql-server.example.com";
            ServerCertificateVerdict verdict = default;

            Assert.ThrowsAny<Exception>(() => SniCommon.ValidateSslServerCertificate(
                connId,
                targetServer,
                hostNameInCertificate: null,
                serverCert: cert,
                validationCertFileName: null,
                policyErrors: SslPolicyErrors.RemoteCertificateChainErrors,
                chain: null,
                ref verdict));

            string expected = $"Connection Id {connId}, targetServerName {targetServer}, SslPolicyError {SslPolicyErrors.RemoteCertificateChainErrors}, SSL Policy certificate chain has errors.";
            Assert.Contains(messages, m => m.EndsWith(expected, StringComparison.Ordinal));
        }

        private sealed class SniTraceListener : EventListener
        {
            private readonly ConcurrentQueue<string> _messages;

            public SniTraceListener(ConcurrentQueue<string> messages)
            {
                _messages = messages;
            }

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "Microsoft.Data.SqlClient.EventSource")
                {
                    EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.Payload is { Count: > 0 } && eventData.Payload[0] is string msg)
                {
                    _messages.Enqueue(msg);
                }
            }
        }
    }
}

#endif
