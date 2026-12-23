// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;
using Microsoft.SqlServer.TDS.Servers;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities
{
    /// <summary>
    /// Opens a connection that has failed over from a simulated primary to the partner the
    /// primary advertised, although the connection string names no partner. Trusted key paths
    /// are configured only for the primary and removed on exit. Must be used in a collection
    /// with parallelization disabled because trusted key paths are process-wide.
    /// </summary>
    internal sealed class ServerProvidedPartnerFailoverScope : IDisposable
    {
        private readonly TdsServer _partner;
        private readonly GatedTdsServer? _primary;
        private readonly SimulatedServerPoolScope? _pool;
        private readonly SqlConnection? _primaryConnection;
        private readonly SqlConnection? _connection;

        /// <summary>Data Source from the connection string.</summary>
        internal string PrimaryDataSource { get; } = string.Empty;

        /// <summary>Partner name that the primary supplied at login.</summary>
        internal string PartnerDataSource { get; } = string.Empty;

        /// <summary>Open connection whose <see cref="SqlConnection.DataSource"/> is the partner.</summary>
        internal SqlConnection Connection => _connection!;

        /// <summary>
        /// Starts both servers and opens a connection through failover. This blocks while the
        /// first attempt against the primary times out.
        /// </summary>
        /// <param name="primaryTrustedKeyPaths">Trusted key paths configured for the primary.</param>
        internal ServerProvidedPartnerFailoverScope(IList<string> primaryTrustedKeyPaths)
        {
            // The partner must report a partner of its own, or the driver rejects it as unmirrored.
            _partner = new TdsServer(new TdsServerArguments { FailoverPartner = "localhost,1234" });
            try
            {
                _partner.Start();
                PartnerDataSource = $"127.0.0.1,{_partner.EndPoint.Port}";

                _primary = new GatedTdsServer(new TdsServerArguments { FailoverPartner = PartnerDataSource });
                _primary.Start();
                PrimaryDataSource = $"127.0.0.1,{_primary.EndPoint.Port}";
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[PrimaryDataSource] = primaryTrustedKeyPaths;

                SqlConnectionStringBuilder builder = new()
                {
                    DataSource = PrimaryDataSource,
                    ConnectRetryInterval = 1,
                    ConnectTimeout = 30,
                    Encrypt = SqlConnectionEncryptOption.Optional,
                    InitialCatalog = "test",
                    MultiSubnetFailover = false,
#if NETFRAMEWORK
                    #pragma warning disable 618 // TransparentNetworkIPResolution is obsolete
                    TransparentNetworkIPResolution = false,
                    #pragma warning restore 618
#endif
                };
                _pool = new SimulatedServerPoolScope(builder);

                // The first login caches the primary's partner for the pool group. Keeping this
                // connection open forces the next open to create a new physical connection.
                _primaryConnection = new SqlConnection(builder.ConnectionString);
                _primaryConnection.Open();

                // The primary no longer answers pre-login, so the next login fails over.
                _primary.WithholdPreLoginResponses();
                _connection = new SqlConnection(builder.ConnectionString);
                _connection.Open();

                if (_connection.DataSource != PartnerDataSource)
                {
                    throw new InvalidOperationException(
                        $"Expected failover to '{PartnerDataSource}', but connected to '{_connection.DataSource}'.");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>
        /// Closes connections before clearing their pool and stopping the servers, then removes
        /// the primary's trusted key paths.
        /// </summary>
        public void Dispose()
        {
            _connection?.Dispose();
            _primaryConnection?.Dispose();
            _pool?.Dispose();
            _primary?.Dispose();
            _partner.Dispose();
            if (PrimaryDataSource.Length != 0)
            {
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Remove(PrimaryDataSource);
            }
        }
    }
}
