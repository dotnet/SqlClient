// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Security;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.FunctionalTests.DataCommon;
using Xunit;

namespace Microsoft.Data.SqlClient.Tests
{
    public class AADAuthenticationTests
    {
        private SqlConnectionStringBuilder _builder;
        private SqlCredential _credential = null;

        [Theory]
        [InlineData("Test combination of Access Token and IntegratedSecurity", new object[] { "Integrated Security", true })]
        [InlineData("Test combination of Access Token and User Id", new object[] { "UID", "sampleUserId" })]
        [InlineData("Test combination of Access Token and Password", new object[] { "PWD", "samplePassword" })]
        [InlineData("Test combination of Access Token and Credentials", new object[] { "sampleUserId" })]
        public void InvalidCombinationOfAccessToken(string description, object[] Params)
        {
            string _ = description; // Using C# Discards as workaround to the XUnit warning.
            _builder = new SqlConnectionStringBuilder
            {
                ["Data Source"] = "sample.database.windows.net"
            };

            if (Params.Length == 1)
            {
                SecureString password = new SecureString();
                password.MakeReadOnly();
                _credential = new SqlCredential((string)Params[0], password);
            }
            else
            {
                _builder[(string)Params[0]] = Params[1];
            }
            InvalidCombinationCheck(_credential);
        }


        private void InvalidCombinationCheck(SqlCredential credential)
        {
            using (SqlConnection connection = new SqlConnection(_builder.ConnectionString, credential))
            {
                Assert.Throws<InvalidOperationException>(() => connection.AccessToken = "SampleAccessToken");
            }
        }

        /// <summary>
        /// Tests whether a dummy SQL Auth provider is registered due to
        /// configuration in an app.config file. This test host supplies the
        /// configuration only on .NET Framework. A dedicated process harness for
        /// untrimmed .NET configuration loading is deferred to #4817.
        ///
        /// See the app.config file in the same directory as this file.
        /// 
        /// The Abstractions authentication registry does not currently support
        /// appsettings.json as a configuration source.
        /// </summary>
        [ConditionalFact(typeof(TestUtility), nameof(TestUtility.IsNetFramework))]
        // CI observed Assert.NotNull() failure: the configured authentication provider was null.
        [Trait("category", "flaky")]
        public async Task IsDummySqlAuthenticationProviderSetByDefault()
        {
            var provider = SqlAuthenticationProvider.GetProvider(SqlAuthenticationMethod.ActiveDirectoryInteractive);

            Assert.NotNull(provider);
            Assert.IsType<DummySqlAuthenticationProvider>(provider);

            var token = await provider.AcquireTokenAsync(null);
            Assert.Equal(token.AccessToken, DummySqlAuthenticationProvider.DUMMY_TOKEN_STR);
        }
    }
}
