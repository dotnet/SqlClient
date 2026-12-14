// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Microsoft.SqlServer.TDS.EndPoint
{
    /// <summary>
    /// Generic TDS parser
    /// </summary>
    public class TDSParser
    {
        /// <summary>
        /// Transport stream that was assigned to this parser prior to connection encryption
        /// </summary>
        private Stream _originalTransport;

        internal bool ExpectTlsHandshakeFailure { get; set; }

        /// <summary>
        /// Writer to log events to
        /// </summary>
        public TextWriter EventLog { get; set; }

        /// <summary>
        /// Protocol stream between the client and the server
        /// </summary>
        protected TDSStream Transport { get; set; }

        /// <summary>
        /// Initialization constructor
        /// </summary>
        public TDSParser(Stream transport)
        {
            // Save original transport
            _originalTransport = transport;

            // Wrap transport layer with TDS
            Transport = new TDSStream(transport, false);
        }

        /// <summary>
        /// Set PreWriteCallback func in Transport (TDSStream)
        /// </summary>
        public void SetTDSStreamPreWriteCallback(Func<byte[], int, int, ushort> funcTDSStreamPreWriteCallBack)
        {
            Transport.PreWriteCallBack = funcTDSStreamPreWriteCallBack;
        }

        /// <summary>
        /// Enable transport encryption
        /// </summary>
        protected void EnableClientTransportEncryption(string server)
        {
            // Check if transport encryption is applied
            if (Transport.InnerStream is SslStream)
            {
                return;
            }

            Log("Enabling client transport encryption...");

            // Wrap TDS stream with auto TDS stream
            AutoTDSStream tds = new AutoTDSStream(Transport, false);

            // We want to wrap each TLS message with PreLogin
            tds.OutgoingMessageType = TDSMessageType.PreLogin;

            // Create multiplexer stream to be able to remove TDS from under SSL
            PlaceholderStream multiplexer = new PlaceholderStream(tds, false);

            // Wrap multiplexer stream with SSL stream
            SslStream ssl = new SslStream(multiplexer, true, new RemoteCertificateValidationCallback(_ValidateServerCertificate));

            // Secure the channel
            ssl.AuthenticateAsClient(server);

            // Replace TDS stream with raw transport stream in multiplexer
            multiplexer.InnerStream = Transport.InnerStream;

            // Upgrade transport stream to SSL
            Transport.InnerStream = ssl;

            Log("Client transport encryption enabled");
        }

        /// <summary>
        /// Enable transport encryption
        /// </summary>
        /// <param name="certificate">Server certificate</param>
        /// <param name="encryptionProtocols">TLS protocols to allow</param>
        /// <param name="tlsFirst">Whether the handshake runs directly on the transport (TDS 8) instead of inside PRELOGIN packets</param>
        protected void EnableServerTransportEncryption(X509Certificate certificate, SslProtocols encryptionProtocols, bool tlsFirst)
        {
            // Check if transport encryption is applied
            if (Transport.InnerStream is SslStream)
            {
                return;
            }

            // The SSL certificate is required for the server to handle transport encryption
            if (certificate == null ||
                (certificate is X509Certificate2 serverCertificate && !serverCertificate.HasPrivateKey))
            {
                throw new AuthenticationException("Server is unable to authenticate transport encryption without a valid SSL certificate.");
            }

            Log("Enabling server transport encryption...");

            PlaceholderStream multiplexer = null;
            Stream handshakeStream = Transport.InnerStream;

            if (!tlsFirst)
            {
                // Wrap TDS stream with auto TDS stream
                AutoTDSStream tds = new AutoTDSStream(Transport, false);

                // We want to wrap each TLS message with PreLogin
                tds.OutgoingMessageType = TDSMessageType.PreLogin;

                // Create multiplexer stream to be able to remove TDS from under SSL
                multiplexer = new PlaceholderStream(tds, false);
                handshakeStream = multiplexer;
            }

            // Wrap the handshake stream with SSL stream
            SslStream ssl = new SslStream(handshakeStream, true);

            // Secure the channel
            try
            {
#if NET
                if (tlsFirst)
                {
                    ssl.AuthenticateAsServer(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        EnabledSslProtocols = encryptionProtocols,
                        ApplicationProtocols = new() { new SslApplicationProtocol("tds/8.0") }
                    });
                }
                else
#endif
                {
                    ssl.AuthenticateAsServer(certificate, false, encryptionProtocols, false);
                }
            }
            catch (AuthenticationException ex) when (ExpectTlsHandshakeFailure)
            {
                ssl.Dispose();
                throw new ExpectedTlsHandshakeFailureException(ex);
            }

            if (multiplexer != null)
            {
                // Replace TDS stream with raw transport stream in multiplexer
                multiplexer.InnerStream = Transport.InnerStream;
            }

            // Upgrade transport stream to SSL
            Transport.InnerStream = ssl;

            Log("Server transport encryption enabled");
        }

        /// <summary>
        /// Disable transport encryption
        /// </summary>
        protected void DisableTransportEncryption()
        {
            // Check if transport stream is using SSL
            if (!(Transport.InnerStream is SslStream))
            {
                return;
            }

            Log("Disabling transport encryption...");

            // Close the SSL stream
            Transport.InnerStream.Close();

            // Use original transport stream
            Transport.InnerStream = _originalTransport;

            Log("Transport encryption disabled");
        }

        /// <summary>
        /// Validate server certificate
        /// </summary>
        private bool _ValidateServerCertificate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors sslPolicyErrors)
        {
            // We always trust server certificate
            return true;
        }

        /// <summary>
        /// Write a string to the log
        /// </summary>
        protected void Log(string text, params object[] args)
        {
            if (EventLog != null)
            {
                EventLog.WriteLine("[TDSParser]: " + text, args);
            }
        }
    }

    /// <summary>
    /// Marks only an explicitly expected authentication rejection from the TLS handshake itself.
    /// </summary>
    internal sealed class ExpectedTlsHandshakeFailureException : Exception
    {
        internal ExpectedTlsHandshakeFailureException(AuthenticationException innerException)
            : base("The expected TLS handshake failed.", innerException)
        {
        }
    }
}
