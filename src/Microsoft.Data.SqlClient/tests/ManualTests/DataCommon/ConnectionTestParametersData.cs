// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.IO;
using Microsoft.SqlServer.TDS.PreLogin;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests.DataCommon
{
    public class ConnectionTestParametersData
    {
        private string _empty = string.Empty;
        // It was advised to store the client certificate in its own folder.
        private static readonly string s_fullPathToCer = Path.Combine(Directory.GetCurrentDirectory(), "clientcert", "localhostcert.cer");
        private static readonly string s_mismatchedcert = Path.Combine(Directory.GetCurrentDirectory(), "clientcert", "mismatchedcert.cer");

        private static readonly string s_hostName = System.Net.Dns.GetHostName();
        public static ConnectionTestParametersData Data { get; } = new ConnectionTestParametersData();
        public List<ConnectionTestParameters> ConnectionTestParametersList { get; set; }

        /// <summary>Provides TLS negotiation and certificate-validation cases for the simulated server.</summary>
        /// <returns>The connection inputs and expected open outcomes.</returns>
        public static TheoryData<ConnectionTestParameters> GetConnectionTestParameters()
        {
            TheoryData<ConnectionTestParameters> data = new();
            foreach (ConnectionTestParameters parameters in Data.ConnectionTestParametersList)
            {
                data.Add(parameters);
            }
            return data;
        }

        public ConnectionTestParametersData()
        {
            // Test cases possible field values for connection parameters:
            // These combinations are based on the possible values of Encrypt, TrustServerCertificate, Certificate, HostNameInCertificate
            /*
             * TDSEncryption | Encrypt    | TrustServerCertificate | Certificate  | HNIC         | TestResults
             * ----------------------------------------------------------------------------------------------
             *   Off         | Optional   |  true                  | valid        | valid name   | true
             *   On          | Mandatory  |  false                 | mismatched   | empty        | false
             *   Required    |            |    x                   | ChainError?  | wrong name?  | 
             */
            ConnectionTestParametersList = new List<ConnectionTestParameters>
            {
                // TDSPreLoginTokenEncryptionType.Off
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Optional, false, _empty, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, false, _empty, _empty, false),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Optional, true, _empty, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, true, _empty, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, false, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, true, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, false, _empty, s_hostName, false),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, true, _empty, s_hostName, true),

                // Explicit pins also apply to Optional login-only TLS.
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Optional, false, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Optional, true, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Optional, false, s_mismatchedcert, _empty, false),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Optional, true, s_mismatchedcert, _empty, true),

                // Without TLS a pin cannot be validated, unless validation is explicitly bypassed.
                new(TDSPreLoginTokenEncryptionType.NotSupported, SqlConnectionEncryptOption.Optional, false, s_fullPathToCer, _empty, false),
                new(TDSPreLoginTokenEncryptionType.NotSupported, SqlConnectionEncryptOption.Optional, true, s_fullPathToCer, _empty, true),

                // TDSPreLoginTokenEncryptionType.On
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Optional, false, _empty, _empty, false),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, false, _empty, _empty, false),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Optional, true, _empty, _empty, true),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, true, _empty, _empty, true),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, false, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, true, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, false, _empty, s_hostName, false),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, true, _empty, s_hostName, true),

                // TDSPreLoginTokenEncryptionType.Required
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Optional, false, _empty, _empty, false),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, false, _empty, _empty, false),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Optional, true, _empty, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, true, _empty, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, false, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, true, s_fullPathToCer, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, false, _empty, s_hostName, false),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, true, _empty, s_hostName, true),

                // Mismatched certificate test
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, false, s_mismatchedcert, _empty, false),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, true, s_mismatchedcert, _empty, false),
                new(TDSPreLoginTokenEncryptionType.Off, SqlConnectionEncryptOption.Mandatory, true, s_mismatchedcert, _empty, true),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, false, s_mismatchedcert, _empty, false),
                new(TDSPreLoginTokenEncryptionType.On, SqlConnectionEncryptOption.Mandatory, true, s_mismatchedcert, _empty, true),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, false, s_mismatchedcert, _empty, false),
                new(TDSPreLoginTokenEncryptionType.Required, SqlConnectionEncryptOption.Mandatory, true, s_mismatchedcert, _empty, true),
            };
        }
    }
}
