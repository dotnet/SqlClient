// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Interop.Common.Sni;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.Sql;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.LocalDb;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.SqlServer.Server;

#if NETFRAMEWORK
using System.Runtime.CompilerServices;
using Interop.Windows.Sni;
using Microsoft.Data.SqlTypes;
#endif

namespace Microsoft.Data.SqlClient.Parser
{
    // The TdsParser Object controls reading/writing to the netlib, parsing the tds,
    // and surfacing objects to the user.
    internal sealed partial class TdsParser
    {
        private static int _objectTypeCount; // EventSource counter
        // @TODO: Replace both fields with the `field` keyword when LangVersion >= 14.
        private static XmlWriterSettings s_asyncXmlWriterSettings;
        private static XmlWriterSettings s_syncXmlWriterSettings;

        private readonly SqlClientLogger _logger = new SqlClientLogger();

        private SspiContextProvider _authenticationProvider;

        internal readonly int _objectID = Interlocked.Increment(ref _objectTypeCount);
        internal int ObjectID => _objectID;

        /// <summary>
        /// Verify client encryption possibility.
        /// </summary>
        private bool ClientOSEncryptionSupport => TdsParserStateObjectFactory.Singleton.ClientOSEncryptionSupport;

        // Default state object for parser
        internal TdsParserStateObject _physicalStateObj = null; // Default stateObj and connection for Dbnetlib and non-MARS SNI.

        // Also, default logical stateObj and connection for MARS over SNI.
        internal TdsParserStateObject _pMarsPhysicalConObj = null; // With MARS enabled, cached physical stateObj and connection.

        // Must keep this around - especially for callbacks on pre-MARS
        // ReadAsync which will return if physical connection broken!
        //
        // Per Instance TDS Parser variables
        //

        // Constants
        private const int constBinBufferSize = 4096; // Size of the buffer used to read input parameter of type Stream
        private const int constTextBufferSize = 4096; // Size of the buffer (in chars) user to read input parameter of type TextReader

        // State variables
        internal TdsParserState _state = TdsParserState.Closed; // status flag for connection

        private string _server = "";                            // name of server that the parser connects to

        internal volatile bool _fResetConnection = false;                 // flag to denote whether we are needing to call sp_reset
        internal volatile bool _fPreserveTransaction = false;             // flag to denote whether we need to preserve the transaction when reseting

        private SqlCollation _defaultCollation;                         // default collation from the server

        private int _defaultCodePage;

        private int _defaultLCID;

        private static readonly Encoding s_utf8EncodingWithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        internal Encoding _defaultEncoding = null;                  // for sql character data

        private static EncryptionOptions s_sniSupportedEncryptionOption = TdsParserStateObjectFactory.Singleton.EncryptionOptions;

        private EncryptionOptions _encryptionOption = s_sniSupportedEncryptionOption;

        private SqlInternalTransaction _currentTransaction;
        private SqlInternalTransaction _pendingTransaction;    // Transaction awaiting server confirmation.
        // SQLHOT 483
        //  need to hold on to the transaction id if distributed transaction merely rolls back without defecting.
        private long _retainedTransactionId = SqlInternalTransaction.NullTransactionId;

        // This counter is used for the entire connection to track the open result count for all
        // operations not under a transaction.
        private int _nonTransactedOpenResultCount = 0;

        // Connection reference
        private SqlConnectionInternal _connHandler;

        // Async/Mars variables
        private bool _fMARS = false;

        internal bool _loginWithFailover = false; // set to true while connect in failover mode so parser state object can adjust its logic

        internal AutoResetEvent _resetConnectionEvent = null;  // Used to serialize executes and call reset on first execute only.

        internal TdsParserSessionPool _sessionPool = null;  // initialized only when we're a MARS parser.

        // SqlStatistics
        private SqlStatistics _statistics = null;

        private bool _statisticsIsInTransaction = false;

        //
        // STATIC TDS Parser variables
        //

        // NIC address caching
        private static byte[] s_nicAddress;             // cache the NIC address from the registry

        // textptr sequence
        private static readonly byte[] s_longDataHeader = { 0x10, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff };

        // XML metadata substitute sequence
        private static readonly byte[] s_xmlMetadataSubstituteSequence = { 0xe7, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0x00 };

        // JSON metadata substitute sequence
        private static readonly byte[] s_jsonMetadataSubstituteSequence = { 0xa7, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0x00 };

        // size of Guid  (e.g. _clientConnectionId, ActivityId.Id)
        private const int GUID_SIZE = 16;
#if NETFRAMEWORK
        private byte[] _tempGuidBytes;
#endif

        // now data length is 1 byte
        // First bit is 1 indicating client support failover partner with readonly intent
        private static readonly byte[] s_featureExtDataAzureSQLSupportFeatureRequest = { 0x01 };

        // NOTE: You must take the internal connection's _parserLock before modifying this
        internal bool _asyncWrite = false;

        private static XmlWriterSettings AsyncXmlWriterSettings =>
            s_asyncXmlWriterSettings ??= new() { CloseOutput = false, ConformanceLevel = ConformanceLevel.Fragment, Async = true };

        private static XmlWriterSettings SyncXmlWriterSettings =>
            s_syncXmlWriterSettings ??= new() { CloseOutput = false, ConformanceLevel = ConformanceLevel.Fragment };

        // Capability records
        internal ConnectionCapabilities Capabilities { get; }

        /// <summary>
        /// Get or set if column encryption is supported by the server.
        /// </summary>
        internal bool IsColumnEncryptionSupported =>
            TceVersionSupported != TdsEnums.TCE_NOT_ENABLED;

        /// <summary>
        /// TCE version supported by the server
        /// </summary>
        internal byte TceVersionSupported => Capabilities.ColumnEncryptionVersion;

        /// <summary>
        /// Server supports retrying when the enclave CEKs sent by the client do not match what is needed for the query to run.
        /// </summary>
        internal bool AreEnclaveRetriesSupported =>
            TceVersionSupported >= TdsEnums.MIN_TCE_VERSION_WITH_ENCLAVE_RETRY_SUPPORT;

        /// <summary>
        /// Type of enclave being used by the server
        /// </summary>
        internal string EnclaveType => Capabilities.ColumnEncryptionEnclaveType;

        internal bool isTcpProtocol { get; set; }
        internal string FQDNforDNSCache { get; set; }

        /// <summary>
        /// Get if data classification is enabled by the server.
        /// </summary>
        internal bool IsDataClassificationEnabled =>
                (DataClassificationVersion != TdsEnums.DATA_CLASSIFICATION_NOT_ENABLED);

        /// <summary>
        /// Get or set data classification version.  A value of 0 means that sensitivity classification is not enabled.
        /// </summary>
        internal int DataClassificationVersion => Capabilities.DataClassificationVersion;

        private SqlCollation _cachedCollation;

#if NET
        static TdsParser()
        {
            // For CoreCLR, we need to register the ANSI Code Page encoding provider before attempting to get an Encoding from a CodePage
            // For a default installation of SqlServer the encoding exchanged during Login is 1252. This encoding is not loaded by default
            // See Remarks at https://msdn.microsoft.com/en-us/library/system.text.encodingprovider(v=vs.110).aspx
            // SqlClient needs to register the encoding providers to make sure that even basic scenarios work with Sql Server.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
#endif

        internal TdsParser(bool MARS, bool fAsynchronous)
        {
            _fMARS = MARS;

            Capabilities = new();

            _physicalStateObj = TdsParserStateObjectFactory.Singleton.CreateTdsParserStateObject(this);
        }

        internal SqlConnectionInternal Connection
        {
            get
            {
                return _connHandler;
            }
        }

        internal SqlInternalTransaction CurrentTransaction
        {
            get
            {
                return _currentTransaction;
            }
            set
            {
                Debug.Assert(value == _currentTransaction
                          || _currentTransaction == null
                          || value == null
                          || (_currentTransaction != null && !_currentTransaction.IsLocal), "attempting to change current transaction?");

                // If there is currently a transaction active, we don't want to
                // change it; this can occur when there is a delegated transaction
                // and the user attempts to do an API begin transaction; in these
                // cases, it's safe to ignore the set.
                if ((_currentTransaction == null && value != null)
                    || (_currentTransaction != null && value == null))
                {
                    _currentTransaction = value;
                }
            }
        }

        internal int DefaultLCID
        {
            get
            {
                return _defaultLCID;
            }
        }

        internal EncryptionOptions EncryptionOptions
        {
            get
            {
                return _encryptionOption;
            }
            set
            {
                _encryptionOption = value;
            }
        }

        internal bool MARSOn
        {
            get
            {
                return _fMARS;
            }
        }

        internal SqlInternalTransaction PendingTransaction
        {
            get
            {
                return _pendingTransaction;
            }
            set
            {
                Debug.Assert(value != null, "setting a non-null PendingTransaction?");
                _pendingTransaction = value;
            }
        }

        internal string Server
        {
            get
            {
                return _server;
            }
        }

        internal TdsParserState State
        {
            get
            {
                return _state;
            }
            set
            {
                _state = value;
            }
        }

        internal SqlStatistics Statistics
        {
            get
            {
                return _statistics;
            }
            set
            {
                _statistics = value;
            }
        }

        private bool IncludeTraceHeader => Capabilities.TraceHeader && SqlClientEventSource.Log.IsEnabled();

        internal int IncrementNonTransactedOpenResultCount()
        {
            // IMPORTANT - this increments the connection wide open result count for all
            // operations not under a transaction!  Do not call if you intend to modify the
            // count for a transaction!
            Debug.Assert(_nonTransactedOpenResultCount >= 0, "Unexpected result count state");
            int result = Interlocked.Increment(ref _nonTransactedOpenResultCount);
            return result;
        }

        internal void DecrementNonTransactedOpenResultCount()
        {
            // IMPORTANT - this decrements the connection wide open result count for all
            // operations not under a transaction!  Do not call if you intend to modify the
            // count for a transaction!
            Interlocked.Decrement(ref _nonTransactedOpenResultCount);
            Debug.Assert(_nonTransactedOpenResultCount >= 0, "Unexpected result count state");
        }

        internal void ProcessPendingAck(TdsParserStateObject stateObj)
        {
            if (stateObj._attentionSent)
            {
                SqlClientEventSource.Log.TryTraceEvent("TdsParser.ProcessPendingAck | INFO | Connection Object Id {0}, State Obj Id {1}, Processing Attention.", _connHandler.ObjectID, stateObj.ObjectID);
                ProcessAttention(stateObj);
            }
        }

        internal void Connect(
            ServerInfo serverInfo,
            SqlConnectionInternal connHandler,
            TimeoutTimer timeout,
            SqlConnectionOptions connectionOptions,

            #if NETFRAMEWORK
            bool withFailover,
            bool isFirstTransparentAttempt,
            bool disableTnir
            #else
            bool withFailover
            #endif
            )
        {
            SqlConnectionEncryptOption encrypt = connectionOptions.Encrypt;
            bool isTlsFirst = (encrypt == SqlConnectionEncryptOption.Strict);
            bool trustServerCert = connectionOptions.TrustServerCertificate;
            bool integratedSecurity = connectionOptions.IntegratedSecurity;
            SqlAuthenticationMethod authType = connectionOptions.Authentication;
            string hostNameInCertificate = connectionOptions.HostNameInCertificate;
            string serverCertificateFilename = connectionOptions.ServerCertificate;

            if (_state != TdsParserState.Closed)
            {
                Debug.Fail("TdsParser.Connect called on non-closed connection!");
                return;
            }

            _connHandler = connHandler;
            _loginWithFailover = withFailover;

            // Clean up all server capabilities from previous status.
            Capabilities.Reset();

            uint sniStatus = TdsParserStateObjectFactory.Singleton.SNIStatus;

            if (sniStatus != TdsEnums.SNI_SUCCESS)
            {
                _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                _physicalStateObj.Dispose();
                ThrowExceptionAndWarning(_physicalStateObj);
                Debug.Fail("SNI returned status != success, but no error thrown?");
            }
            else
            {
                SqlClientEventSource.Log.TryTraceEvent("TdsParser.Connect | SEC | Connection Object Id {0}, Authentication Mode: {1}", _connHandler.ObjectID,
                    authType == SqlAuthenticationMethod.NotSpecified ? SqlAuthenticationMethod.SqlPassword.ToString() : authType.ToString());
            }

            // Encryption is not supported on SQL Local DB - disable it if they have only specified Mandatory
            if (connHandler.ConnectionOptions.LocalDBInstance != null)
            {
#if NETFRAMEWORK
                // Create LocalDB instance if necessary
                LocalDbApi.CreateLocalDbInstance(connHandler.ConnectionOptions.LocalDBInstance);
#endif
                if (encrypt == SqlConnectionEncryptOption.Mandatory)
                {
                    encrypt = SqlConnectionEncryptOption.Optional;
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|SEC> Encryption will be disabled as target server is a SQL Local DB instance.");
                }
            }

            _authenticationProvider = null;

            // AD Integrated behaves like Windows integrated when connecting to a non-fedAuth server
            if (integratedSecurity || authType == SqlAuthenticationMethod.ActiveDirectoryIntegrated)
            {
                _authenticationProvider = Connection._sspiContextProvider ?? _physicalStateObj.CreateSspiContextProvider();

                SqlClientEventSource.Log.TryTraceEvent("TdsParser.Connect | SEC | SSPI or Active Directory Authentication Library loaded for SQL Server based integrated authentication");
            }

            // if Strict encryption (i.e. isTlsFirst) is chosen trust server certificate should always be false.
            if (isTlsFirst)
            {
                trustServerCert = false;
            }

            byte[] instanceName = null;

            Debug.Assert(_connHandler != null, "SqlConnectionInternalTds handler can not be null at this point.");
            _connHandler.TimeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.PreLoginBegin);
            _connHandler.TimeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.InitializeConnection);

            bool fParallel = _connHandler.MultiSubnetFailover;
            TransparentNetworkResolutionState transparentNetworkResolutionState;
            int totalTimeout;

#if NETFRAMEWORK
            if (_connHandler.ConnectionOptions.TransparentNetworkIPResolution && !disableTnir)
            {
                if (isFirstTransparentAttempt)
                {
                    transparentNetworkResolutionState = TransparentNetworkResolutionState.SequentialMode;
                }
                else
                {
                    transparentNetworkResolutionState = TransparentNetworkResolutionState.ParallelMode;
                }
            }
            else
            {
                transparentNetworkResolutionState = TransparentNetworkResolutionState.DisabledMode;
            }
            totalTimeout = _connHandler.ConnectionOptions.ConnectTimeout;
#else
            transparentNetworkResolutionState = TransparentNetworkResolutionState.DisabledMode;
            totalTimeout = -1;
#endif

            FQDNforDNSCache = serverInfo.ResolvedServerName;

            int commaPos = FQDNforDNSCache.IndexOf(",", StringComparison.Ordinal);
            if (commaPos != -1)
            {
                FQDNforDNSCache = FQDNforDNSCache.Substring(0, commaPos);
            }

            _connHandler.pendingSQLDNSObject = null;

            // AD Integrated behaves like Windows integrated when connecting to a non-fedAuth server
            _physicalStateObj.CreatePhysicalSNIHandle(
                serverInfo.ExtendedServerName,
                timeout,
                out instanceName,
                out var resolvedServerSpn,
                false,
                true,
                fParallel,
                transparentNetworkResolutionState,
                totalTimeout,
                _connHandler.ConnectionOptions.IPAddressPreference,
                FQDNforDNSCache,
                ref _connHandler.pendingSQLDNSObject,
                serverInfo.ServerSPN,
                integratedSecurity || authType == SqlAuthenticationMethod.ActiveDirectoryIntegrated,
                isTlsFirst,
                hostNameInCertificate,
                serverCertificateFilename);

            if (TdsEnums.SNI_SUCCESS != _physicalStateObj.Status)
            {
                _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));

                // Since connect failed, free the unmanaged connection memory.
                // HOWEVER - only free this after the netlib error was processed - if you
                // don't, the memory for the connection object might not be accurate and thus
                // a bad error could be returned (as it was when it was freed to early for me).
                _physicalStateObj.Dispose();
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|ERR|SEC> Login failure");
                ThrowExceptionAndWarning(_physicalStateObj);
                Debug.Fail("SNI returned status != success, but no error thrown?");
            }

            _server = serverInfo.ResolvedServerName;

            if (connHandler.PoolGroupProviderInfo != null)
            {
                // If we are pooling, check to see if we were processing an
                // alias which has changed, which means we need to clean out
                // the pool. See Webdata 104293.
                // This should not apply to routing, as it is not an alias change, routed connection
                // should still use VNN of AlwaysOn cluster as server for pooling purposes.
                connHandler.PoolGroupProviderInfo.AliasCheck(serverInfo.PreRoutingServerName == null ?
                    serverInfo.ResolvedServerName : serverInfo.PreRoutingServerName);
            }
            _state = TdsParserState.OpenNotLoggedIn;
            _physicalStateObj.SniContext = SniContext.Snix_PreLoginBeforeSuccessfulWrite;
            _physicalStateObj.TimeoutTime = timeout.IsInfinite ? long.MaxValue : timeout.ExpirationTicks;

            bool marsCapable = false;

            _connHandler.TimeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.InitializeConnection);
            _connHandler.TimeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake);

            uint result = _physicalStateObj.SniGetConnectionId(ref _connHandler._clientConnectionId);
            Debug.Assert(result == TdsEnums.SNI_SUCCESS, "Unexpected failure state upon calling SniGetConnectionId");

            if (_connHandler.pendingSQLDNSObject == null)
            {
                // for DNS Caching phase 1
                _physicalStateObj.AssignPendingDNSInfo(serverInfo.UserProtocol, FQDNforDNSCache, ref _connHandler.pendingSQLDNSObject);
            }

            if (!ClientOSEncryptionSupport)
            {
                //If encryption is required, an error will be thrown.
                if (encrypt != SqlConnectionEncryptOption.Optional)
                {
                    _physicalStateObj.AddError(new SqlError(TdsEnums.ENCRYPTION_NOT_SUPPORTED, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.EncryptionNotSupportedByClient(), "", 0));
                    _physicalStateObj.Dispose();
                    ThrowExceptionAndWarning(_physicalStateObj);
                }
                _encryptionOption = EncryptionOptions.NOT_SUP;
            }

            // UNDONE - send "" for instance now, need to fix later
            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|SEC> Sending prelogin handshake");
            SendPreLoginHandshake(instanceName, encrypt, integratedSecurity, serverCertificateFilename);

            _connHandler.TimeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake);
            _connHandler.TimeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake);

            _physicalStateObj.SniContext = SniContext.Snix_PreLogin;
            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|SEC> Consuming prelogin handshake");
            PreLoginHandshakeStatus status = ConsumePreLoginHandshake(
                encrypt,
                trustServerCert,
                integratedSecurity,
                out marsCapable,
                out _connHandler._fedAuthRequired,
                isTlsFirst,
                serverCertificateFilename);

            if (status == PreLoginHandshakeStatus.InstanceFailure)
            {
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|SEC> Prelogin handshake unsuccessful. Reattempting prelogin handshake");
                _physicalStateObj.Dispose(); // Close previous connection

                // The retry is a new physical connection: discard anything the failed connection
                // recorded (for example, Strict mode and protocol from a TLS-first handshake).
                _connHandler?.EncryptionInfoAccumulator?.Reset();
                // On Instance failure re-connect and flush SNI named instance cache.
                _physicalStateObj.SniContext = SniContext.Snix_Connect;
                _physicalStateObj.CreatePhysicalSNIHandle(
                    serverInfo.ExtendedServerName,
                    timeout,
                    out instanceName,
                    out resolvedServerSpn,
                    true,
                    true,
                    fParallel,
                    transparentNetworkResolutionState,
                    totalTimeout,
                    _connHandler.ConnectionOptions.IPAddressPreference,
                    FQDNforDNSCache,
                    ref _connHandler.pendingSQLDNSObject,
                    serverInfo.ServerSPN,
                    integratedSecurity,
                    isTlsFirst,
                    hostNameInCertificate,
                    serverCertificateFilename);

                if (TdsEnums.SNI_SUCCESS != _physicalStateObj.Status)
                {
                    _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|ERR|SEC> Login failure");
                    ThrowExceptionAndWarning(_physicalStateObj);
                }

                uint retCode = _physicalStateObj.SniGetConnectionId(ref _connHandler._clientConnectionId);

                Debug.Assert(retCode == TdsEnums.SNI_SUCCESS, "Unexpected failure state upon calling SniGetConnectionId");
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|SEC> Sending prelogin handshake");

                if (_connHandler.pendingSQLDNSObject == null)
                {
                    // for DNS Caching phase 1
                    _physicalStateObj.AssignPendingDNSInfo(serverInfo.UserProtocol, FQDNforDNSCache, ref _connHandler.pendingSQLDNSObject);
                }

                SendPreLoginHandshake(instanceName, encrypt, integratedSecurity, serverCertificateFilename);
                status = ConsumePreLoginHandshake(
                    encrypt,
                    trustServerCert,
                    integratedSecurity,
                    out marsCapable,
                    out _connHandler._fedAuthRequired,
                    isTlsFirst,
                    serverCertificateFilename);

                if (status == PreLoginHandshakeStatus.InstanceFailure)
                {
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|ERR|SEC> Prelogin handshake unsuccessful. Login failure");
                    throw SQL.InstanceFailure();
                }
            }
            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Connect|SEC> Prelogin handshake successful");

            if (_authenticationProvider is { })
            {
                _authenticationProvider.Initialize(serverInfo, _physicalStateObj, this, resolvedServerSpn.Primary, resolvedServerSpn.Secondary);
            }

            if (_fMARS && marsCapable)
            {
                // if user explicitly disables mars or mars not supported, don't create the session pool
                _sessionPool = new TdsParserSessionPool(this);
            }
            else
            {
                _fMARS = false;
            }
            return;
        }

        internal void RemoveEncryption()
        {
            Debug.Assert(_encryptionOption == EncryptionOptions.LOGIN, "Invalid encryption option state");

            uint error = _physicalStateObj.DisableSsl();

            if (error != TdsEnums.SNI_SUCCESS)
            {
                _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                ThrowExceptionAndWarning(_physicalStateObj);
            }

            // create a new packet encryption changes the internal packet size Bug# 228403
            _physicalStateObj.ClearAllWritePackets();
        }

        internal void EnableMars()
        {
            if (_fMARS)
            {
                // Cache physical stateObj and connection.
                _pMarsPhysicalConObj = _physicalStateObj;

#if NET
                if (LocalAppContextSwitches.UseManagedNetworking)
                {
                    _pMarsPhysicalConObj.IncrementPendingCallbacks();
                }
#endif

                uint info = 0;
                uint error = _pMarsPhysicalConObj.EnableMars(ref info);

                if (error != TdsEnums.SNI_SUCCESS)
                {
                    _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                    ThrowExceptionAndWarning(_physicalStateObj);
                }

                error = _pMarsPhysicalConObj.PostReadAsyncForMars(_physicalStateObj);
                if (error != TdsEnums.SNI_SUCCESS_IO_PENDING)
                {
                    Debug.Assert(error != TdsEnums.SNI_SUCCESS, "Unexpected successful read async on physical connection before enabling MARS!");
                    _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                    ThrowExceptionAndWarning(_physicalStateObj);
                }

                _physicalStateObj = CreateSession(); // Create and open default MARS stateObj and connection.
            }
        }

        internal TdsParserStateObject CreateSession()
        {
            TdsParserStateObject session = TdsParserStateObjectFactory.Singleton.CreateSessionObject(this, _pMarsPhysicalConObj, true);
            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.CreateSession|ADV> {0} created session {1}", ObjectID, session.ObjectID);
            return session;
        }

        internal TdsParserStateObject GetSession(object owner)
        {
            TdsParserStateObject session = null;

            // TODO: Ideally, we would not care what we do here -- the session pooler would know whether it should have either one (non-MARS) or many (MARS) sessions.

            if (MARSOn)
            {
                session = _sessionPool.GetSession(owner);

                Debug.Assert(!session.HasPendingData, "pending data on a pooled MARS session");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.GetSession|ADV> {0} getting session {1} from pool", ObjectID, session.ObjectID);
            }
            else
            {
                session = _physicalStateObj;
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.GetSession|ADV> {0} getting physical session {1}", ObjectID, session.ObjectID);
            }
            Debug.Assert(session._outputPacketNumber == 1, "The packet number is expected to be 1");
            return session;
        }

        internal void PutSession(TdsParserStateObject session)
        {
            session.AssertStateIsClean();

            if (MARSOn)
            {
                // This will take care of disposing if the parser is closed
                _sessionPool.PutSession(session);
            }
            else if ((_state == TdsParserState.Closed) || (_state == TdsParserState.Broken))
            {
                // Parser is closed\broken - dispose the stateObj
                Debug.Assert(session == _physicalStateObj, "MARS is off, but session to close is not the _physicalStateObj");
                _physicalStateObj.SniContext = SniContext.Snix_Close;
#if DEBUG
                _physicalStateObj.InvalidateDebugOnlyCopyOfSniContext();
#endif
                _physicalStateObj.Dispose();
            }
            else
            {
                // Non-MARS, and session is ok - remove its owner
                _physicalStateObj.Owner = null;
            }
        }

        private void SendPreLoginHandshake(
            byte[] instanceName,
            SqlConnectionEncryptOption encrypt,
            bool integratedSecurity,
            string serverCertificateFilename)
        {
            if (encrypt == SqlConnectionEncryptOption.Strict)
            {
                //Always validate the certificate when in strict encryption mode
                uint info = TdsEnums.SNI_SSL_VALIDATE_CERTIFICATE | TdsEnums.SNI_SSL_USE_SCHANNEL_CACHE | TdsEnums.SNI_SSL_SEND_ALPN_EXTENSION;

                // Strict is a connection invariant: record it before the TLS-first handshake.
                _connHandler?.EncryptionInfoAccumulator?.Mode = SqlConnectionEncryptionMode.Strict;
                EnableSsl(info, encrypt, integratedSecurity, serverCertificateFilename);

                // Since encryption has already been negotiated, we need to set encryption not supported in
                // prelogin so that we don't try to negotiate encryption again during ConsumePreLoginHandshake.
                _encryptionOption = EncryptionOptions.NOT_SUP;
            }

            // PreLoginHandshake buffer consists of:
            // 1) Standard header, with type = MT_PRELOGIN
            // 2) Consecutive 5 bytes for each option, (1 byte length, 2 byte offset, 2 byte payload length)
            // 3) Consecutive data blocks for each option

            // NOTE: packet data needs to be big endian - not the standard little endian used by
            // the rest of the parser.

            _physicalStateObj._outputMessageType = TdsEnums.MT_PRELOGIN;

            // Initialize option offset into payload buffer
            // 5 bytes for each option (1 byte length, 2 byte offset, 2 byte payload length)
            int offset = (int)PreLoginOptions.NUMOPT * 5 + 1;

            byte[] payload = new byte[(int)PreLoginOptions.NUMOPT * 5 + TdsEnums.MAX_PRELOGIN_PAYLOAD_LENGTH];
            int payloadLength = 0;

            // UNDONE - need to do some length verification to ensure packet does not
            // get too big!!!  Not beyond it's max length!

            for (int option = (int)PreLoginOptions.VERSION; option < (int)PreLoginOptions.NUMOPT; option++)
            {
                int optionDataSize = 0;

                // Fill in the option
                _physicalStateObj.WriteByte((byte)option);

                // Fill in the offset of the option data
                _physicalStateObj.WriteByte((byte)((offset & 0xff00) >> 8)); // send upper order byte
                _physicalStateObj.WriteByte((byte)(offset & 0x00ff)); // send lower order byte

                switch (option)
                {
                    case (int)PreLoginOptions.VERSION:
                        Version systemDataVersion = ADP.GetAssemblyVersion();

                        // Major and minor
                        payload[payloadLength++] = (byte)(systemDataVersion.Major & 0xff);
                        payload[payloadLength++] = (byte)(systemDataVersion.Minor & 0xff);

                        // Build (Big Endian)
                        payload[payloadLength++] = (byte)((systemDataVersion.Build & 0xff00) >> 8);
                        payload[payloadLength++] = (byte)(systemDataVersion.Build & 0xff);

                        // Sub-build (Little Endian)
                        payload[payloadLength++] = (byte)(systemDataVersion.Revision & 0xff);
                        payload[payloadLength++] = (byte)((systemDataVersion.Revision & 0xff00) >> 8);
                        offset += 6;
                        optionDataSize = 6;
                        break;

                    case (int)PreLoginOptions.ENCRYPT:
                        if (_encryptionOption == EncryptionOptions.NOT_SUP)
                        {
                            //If OS doesn't support encryption and encryption is not required, inform server "not supported" by client.
                            payload[payloadLength] = (byte)EncryptionOptions.NOT_SUP;
                        }
                        else
                        {
                            // Else, inform server of user request.
                            if (encrypt == SqlConnectionEncryptOption.Mandatory)
                            {
                                payload[payloadLength] = (byte)EncryptionOptions.ON;
                                _encryptionOption = EncryptionOptions.ON;
                            }
                            else
                            {
                                payload[payloadLength] = (byte)EncryptionOptions.OFF;
                                _encryptionOption = EncryptionOptions.OFF;
                            }
                        }

                        payloadLength += 1;
                        offset += 1;
                        optionDataSize = 1;
                        break;

                    case (int)PreLoginOptions.INSTANCE:
                        int i = 0;

                        while (instanceName[i] != 0)
                        {
                            payload[payloadLength] = instanceName[i];
                            payloadLength++;
                            i++;
                        }

                        payload[payloadLength] = 0; // null terminate
                        payloadLength++;
                        i++;

                        offset += i;
                        optionDataSize = i;
                        break;

                    case (int)PreLoginOptions.THREADID:
                        int threadID = TdsParserStaticMethods.GetCurrentThreadIdForTdsLoginOnly();

                        payload[payloadLength++] = (byte)((0xff000000 & threadID) >> 24);
                        payload[payloadLength++] = (byte)((0x00ff0000 & threadID) >> 16);
                        payload[payloadLength++] = (byte)((0x0000ff00 & threadID) >> 8);
                        payload[payloadLength++] = (byte)(0x000000ff & threadID);
                        offset += 4;
                        optionDataSize = 4;
                        break;

                    case (int)PreLoginOptions.MARS:
                        payload[payloadLength++] = (byte)(_fMARS ? 1 : 0);
                        offset += 1;
                        optionDataSize += 1;
                        break;

                    case (int)PreLoginOptions.TRACEID:
                        SerializeGuid(_connHandler._clientConnectionId, payload.AsSpan(payloadLength, GUID_SIZE));
                        payloadLength += GUID_SIZE;
                        offset += GUID_SIZE;
                        optionDataSize = GUID_SIZE;

                        ActivityCorrelator.ActivityId actId = ActivityCorrelator.Next();
                        SerializeGuid(actId.Id, payload.AsSpan(payloadLength, GUID_SIZE));
                        payloadLength += GUID_SIZE;
                        payload[payloadLength++] = (byte)(0x000000ff & actId.Sequence);
                        payload[payloadLength++] = (byte)((0x0000ff00 & actId.Sequence) >> 8);
                        payload[payloadLength++] = (byte)((0x00ff0000 & actId.Sequence) >> 16);
                        payload[payloadLength++] = (byte)((0xff000000 & actId.Sequence) >> 24);
                        int actIdSize = GUID_SIZE + sizeof(uint);
                        offset += actIdSize;
                        optionDataSize += actIdSize;

                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.SendPreLoginHandshake|INFO> ClientConnectionID {0}, ActivityID {1}", _connHandler?._clientConnectionId, actId);
                        break;

                    case (int)PreLoginOptions.FEDAUTHREQUIRED:
                        payload[payloadLength++] = 0x01;
                        offset += 1;
                        optionDataSize += 1;
                        break;

                    default:
                        Debug.Fail("UNKNOWN option in SendPreLoginHandshake");
                        break;
                }

                // Write data length
                _physicalStateObj.WriteByte((byte)((optionDataSize & 0xff00) >> 8));
                _physicalStateObj.WriteByte((byte)(optionDataSize & 0x00ff));
            }

            // Write out last option - to let server know the second part of packet completed
            _physicalStateObj.WriteByte((byte)PreLoginOptions.LASTOPT);

            // Write out payload
            _physicalStateObj.WriteByteArray(payload, payloadLength, 0);

            // Flush packet
            _physicalStateObj.WritePacket(TdsEnums.HARDFLUSH);
        }

        private void EnableSsl(uint info, SqlConnectionEncryptOption encrypt, bool integratedSecurity, string serverCertificateFilename)
        {
            uint error = 0;

            if (encrypt && !integratedSecurity)
            {
                // optimization: in case of SQL Authentication and encryption in TDS, set SNI_SSL_IGNORE_CHANNEL_BINDINGS
                // to let SNI know that it does not need to allocate/retrieve the Channel Bindings from the SSL context.
                // This applies to Native SNI
                info |= TdsEnums.SNI_SSL_IGNORE_CHANNEL_BINDINGS;
            }

#if NETFRAMEWORK
            Debug.Assert((_encryptionOption & EncryptionOptions.CLIENT_CERT) == 0, "Client certificate authentication support has been removed");
#endif
            EncryptionInfoAccumulator accumulator = _connHandler?.EncryptionInfoAccumulator;

            // Managed SNI records the handshake into the accumulator from its certificate
            // validation callback, before EnableSsl returns. Native SNI records it when EnableSsl
            // fails, and otherwise once the handshake wait below completes. Either way a failed
            // handshake's login exception still carries what was observed.
            error = _physicalStateObj.EnableSsl(ref info, encrypt == SqlConnectionEncryptOption.Strict, serverCertificateFilename, accumulator);

            if (error != TdsEnums.SNI_SUCCESS)
            {
                _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                ThrowExceptionAndWarning(_physicalStateObj);
            }

            SslProtocols protocol = 0;

            // in the case where an async connection is made, encryption is used and Windows Authentication is used,
            // wait for SSL handshake to complete, so that the SSL context is fully negotiated before we try to use its
            // Channel Bindings as part of the Windows Authentication context build (SSL handshake must complete
            // before calling SNISecGenClientContext).
#if NET
            if (OsConstants.IsWindows)
#endif
            {
                error = _physicalStateObj.WaitForSSLHandShakeToComplete(out protocol, accumulator);
                if (error != TdsEnums.SNI_SUCCESS)
                {
                    _physicalStateObj.AddError(ProcessSNIError(_physicalStateObj));
                    ThrowExceptionAndWarning(_physicalStateObj);
                }
            }

            string warningMessage = protocol.GetProtocolWarning();
            if (!string.IsNullOrEmpty(warningMessage))
            {
                if (!encrypt && LocalAppContextSwitches.SuppressInsecureTlsWarning)
                {
                    // Skip console warning
                    SqlClientEventSource.Log.TryTraceEvent("<sc|{0}|{1}|{2}>{3}", nameof(TdsParser), nameof(EnableSsl), SqlClientLogger.LogLevel.Warning, warningMessage);
                }
                else
                {
                    // This logs console warning of insecure protocol in use.
                    _logger.LogWarning(nameof(TdsParser), nameof(EnableSsl), warningMessage);
                }
            }

            // A transport that did not record a protocol (an SNI library without the capture
            // exports, or one that reported none) reports it from the completed handshake instead.
            if (accumulator?.Protocol is null)
            {
                RecordNegotiatedProtocol(protocol);
            }

            // create a new packet encryption changes the internal packet size Bug# 228403
            _physicalStateObj.ClearAllWritePackets();
        }

        /// <summary>
        /// The size of a PRELOGIN option header that follows the option token: a 2-byte data
        /// offset and a 2-byte data length.
        /// </summary>
        private const int PreLoginOptionHeaderSize = 4;

        /// <summary>
        /// Returns the exact data length the server must declare for a PRELOGIN option whose
        /// value the client reads, or <see langword="null"/> for options whose value the client
        /// does not read (including unknown options), which may declare any length.
        /// </summary>
        private static int? GetExpectedPreLoginOptionLength(int option) => option switch
        {
            // UL_VERSION (4 bytes) followed by US_SUBBUILD (2 bytes).
            (int)PreLoginOptions.VERSION => 6,
            (int)PreLoginOptions.ENCRYPT => 1,
            (int)PreLoginOptions.INSTANCE => 1,
            (int)PreLoginOptions.MARS => 1,
            (int)PreLoginOptions.FEDAUTHREQUIRED => 1,
            _ => null,
        };

        /// <summary>
        /// Reads and validates the PRELOGIN option header that starts at
        /// <paramref name="headerOffset"/>: a big-endian 2-byte data offset followed by a
        /// big-endian 2-byte data length. The header must lie within
        /// <paramref name="preLoginResponse"/>, the declared length must equal
        /// <paramref name="expectedBytes"/> when one is given, and the option data the header
        /// describes must lie within <paramref name="preLoginResponse"/>.
        /// </summary>
        /// <param name="preLoginResponse">The PRELOGIN response.</param>
        /// <param name="headerOffset">The offset of the option header.</param>
        /// <param name="expectedBytes">
        /// The exact data length the option must declare, or <see langword="null"/> to accept
        /// any declared length for options whose data the client does not read.
        /// </param>
        /// <returns>
        /// The offset and length of the option data within
        /// <paramref name="preLoginResponse"/>.
        /// </returns>
        private (int DataOffset, int DataLength) ReadPreLoginOptionHeader(
            byte[] preLoginResponse,
            int headerOffset,
            int? expectedBytes)
        {
            if (headerOffset + PreLoginOptionHeaderSize > preLoginResponse.Length)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin option header at offset {1} exceeds response length {2}.",
                    ObjectID, headerOffset, preLoginResponse.Length);
                throw SQL.ParsingErrorOffset(ParsingErrorState.CorruptedTdsStream, headerOffset);
            }

            int dataOffset = preLoginResponse[headerOffset] << 8
                | preLoginResponse[headerOffset + 1];
            int dataLength = preLoginResponse[headerOffset + 2] << 8
                | preLoginResponse[headerOffset + 3];

            if (expectedBytes.HasValue && dataLength != expectedBytes.Value)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin option length {1} does not match expected length {2}.",
                    ObjectID, dataLength, expectedBytes.Value);
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, dataLength);
            }

            if (dataOffset + dataLength > preLoginResponse.Length)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin option data at offset {1} with length {2} exceeds response " +
                    "length {3}.",
                    ObjectID, dataOffset, dataLength, preLoginResponse.Length);
                throw SQL.ParsingErrorOffset(ParsingErrorState.CorruptedTdsStream, dataOffset);
            }

            return (dataOffset, dataLength);
        }

        /// <summary>
        /// Records the TLS protocol negotiated by a TLS handshake that completed successfully on the
        /// in-progress login attempt. The encryption mode was already recorded when it was selected.
        /// </summary>
        private void RecordNegotiatedProtocol(SslProtocols protocol)
        {
            EncryptionInfoAccumulator accumulator = _connHandler?.EncryptionInfoAccumulator;
            if (accumulator is null)
            {
                return;
            }

#if NET
            // The handshake wait (and so the protocol) is only performed on Windows above. Managed
            // SNI reports the protocol from the completed SslStream without side effects, so query
            // it here for encryption info only; it is intentionally not fed into the insecure TLS
            // warning to preserve existing behavior.
            if (protocol == SslProtocols.None && !OsConstants.IsWindows)
            {
                if (_physicalStateObj.WaitForSSLHandShakeToComplete(out SslProtocols reported, encryptionInfo: null) == TdsEnums.SNI_SUCCESS)
                {
                    protocol = reported;
                }
            }
#endif

            accumulator.Protocol = protocol;
        }

        /// <summary>
        /// Maps the encryption option resolved by the pre-login exchange to the encryption mode
        /// reported for the connection. Strict (TDS 8) is recorded separately, before pre-login.
        /// </summary>
        /// <param name="option">
        /// The option returned by <see cref="NegotiateEncryptionOption"/>, or the client's own
        /// option when the server's pre-login response carried no encryption option.
        /// </param>
        /// <returns>
        /// <see cref="SqlConnectionEncryptionMode.LoginOnly"/> for
        /// <see cref="EncryptionOptions.LOGIN"/> (TLS removed after LOGIN7),
        /// <see cref="SqlConnectionEncryptionMode.Full"/> for <see cref="EncryptionOptions.ON"/>
        /// (all traffic encrypted), and otherwise <see cref="SqlConnectionEncryptionMode.None"/>
        /// (no TLS).
        /// </returns>
        private static SqlConnectionEncryptionMode GetEncryptionMode(EncryptionOptions option) =>
            option switch
            {
                EncryptionOptions.LOGIN => SqlConnectionEncryptionMode.LoginOnly,
                EncryptionOptions.ON => SqlConnectionEncryptionMode.Full,
                _ => SqlConnectionEncryptionMode.None,
            };

        /// <summary>
        /// Resolves the encryption option for the connection from the client's option and the
        /// encryption option of the server's pre-login response.
        /// </summary>
        /// <remarks>
        /// <list type="table">
        /// <listheader>
        /// <term>Client and server options</term><description>Result</description>
        /// </listheader>
        /// <item>
        /// <term>OFF and OFF</term><description>LOGIN: only the login is encrypted.</description>
        /// </item>
        /// <item>
        /// <term>OFF and REQ</term><description>ON: all traffic is encrypted.</description>
        /// </item>
        /// <item>
        /// <term>OFF and any other</term><description>OFF: no encryption.</description>
        /// </item>
        /// <item>
        /// <term>NOT_SUP and REQ</term>
        /// <description>Error: the client does not support encryption.</description>
        /// </item>
        /// <item>
        /// <term>Any other and NOT_SUP</term>
        /// <description>Error: the server does not support encryption.</description>
        /// </item>
        /// <item>
        /// <term>Otherwise</term><description>The client's option, unchanged.</description>
        /// </item>
        /// </list>
        /// </remarks>
        /// <param name="clientOption">
        /// The client's encryption option sent in its pre-login request.
        /// </param>
        /// <param name="serverOption">
        /// The encryption option of the server's pre-login response.
        /// </param>
        /// <returns>The resolved encryption option.</returns>
        private EncryptionOptions NegotiateEncryptionOption(
            EncryptionOptions clientOption,
            EncryptionOptions serverOption)
        {
            switch (clientOption)
            {
                case EncryptionOptions.OFF:
                    if (serverOption == EncryptionOptions.OFF)
                    {
                        // Only encrypt login.
                        return EncryptionOptions.LOGIN;
                    }
                    if (serverOption == EncryptionOptions.REQ)
                    {
                        // Encrypt all.
                        return EncryptionOptions.ON;
                    }
                    // NOT_SUP: No encryption.
                    return clientOption;

                case EncryptionOptions.NOT_SUP:
                    if (serverOption == EncryptionOptions.REQ)
                    {
                        // Server requires encryption, but client does not support it.
                        _physicalStateObj.AddError(new SqlError(TdsEnums.ENCRYPTION_NOT_SUPPORTED, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.EncryptionNotSupportedByClient(), "", 0));
                        _physicalStateObj.Dispose();
                        ThrowExceptionAndWarning(_physicalStateObj);
                    }
                    return clientOption;

                default:
                    // Any other client option needs encryption
                    if (serverOption == EncryptionOptions.NOT_SUP)
                    {
                        _physicalStateObj.AddError(new SqlError(TdsEnums.ENCRYPTION_NOT_SUPPORTED, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.EncryptionNotSupportedByServer(), "", 0));
                        _physicalStateObj.Dispose();
                        ThrowExceptionAndWarning(_physicalStateObj);
                    }
                    return clientOption;
            }
        }

        private PreLoginHandshakeStatus ConsumePreLoginHandshake(
            SqlConnectionEncryptOption encrypt,
            bool trustServerCert,
            bool integratedSecurity,
            out bool marsCapable,
            out bool fedAuthRequired,
            bool tlsFirst,
            string serverCertificateFilename)
        {
            // Assign default values
            marsCapable = _fMARS;
            fedAuthRequired = false;
            Debug.Assert(_physicalStateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = _physicalStateObj.TryReadNetworkPacket();
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            if (_physicalStateObj._inBytesRead == 0)
            {
                // If the server did not respond then something has gone wrong and we need to close the connection
                _physicalStateObj.AddError(new SqlError(0, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.PreloginError(), "", 0));
                _physicalStateObj.Dispose();
                ThrowExceptionAndWarning(_physicalStateObj);
            }

            if (_physicalStateObj.TryProcessHeader() != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            if (_physicalStateObj._inBytesPacket > TdsEnums.MAX_PACKET_SIZE || _physicalStateObj._inBytesPacket <= 0)
            {
                throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
            }
            byte[] payload = new byte[_physicalStateObj._inBytesPacket];

            Debug.Assert(_physicalStateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            result = _physicalStateObj.TryReadByteArray(payload, payload.Length);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            if (payload[0] == 0xaa)
            {
                // If the first byte is 0xAA, we are connecting to a 6.5 or earlier server, which
                // is not supported.  SQL BU DT 296425
                throw SQL.InvalidSQLServerVersionUnknown();
            }

            int offset = 0;
            int option = payload[offset++];
            bool serverSupportsEncryption = false;
            bool encryptionOptionPresent = false;
            bool terminatorFound = false;

            // The number of response bytes described by the option tokens, option headers and
            // option data read so far. A well-formed response is fully described by its options
            // and the terminator, so any mismatch with the response length means bytes that
            // belong to no option, or bytes claimed by more than one option.
            int describedBytes = 0;

            while (true)
            {
                if (option == (byte)PreLoginOptions.LASTOPT)
                {
                    terminatorFound = true;
                    describedBytes++;
                    break;
                }

                (int dataOffset, int dataLength) = ReadPreLoginOptionHeader(
                    payload, offset, GetExpectedPreLoginOptionLength(option));
                offset += PreLoginOptionHeaderSize;
                describedBytes += 1 + PreLoginOptionHeaderSize + dataLength;

                switch (option)
                {
                    case (int)PreLoginOptions.VERSION:
                        byte majorVersion = payload[dataOffset];
                        byte minorVersion = payload[dataOffset + 1];
                        int level = (payload[dataOffset + 2] << 8) |
                                             payload[dataOffset + 3];
                        break;

                    case (int)PreLoginOptions.ENCRYPT:
                        encryptionOptionPresent = true;
                        if (tlsFirst)
                        {
                            // Can skip/ignore this option's value if we are doing TDS 8.
                            break;
                        }

                        EncryptionOptions serverOption = ((EncryptionOptions)payload[dataOffset]) & EncryptionOptions.OPTIONS_MASK;

                        /* internal enum EncryptionOptions {
                            OFF,
                            ON,
                            NOT_SUP,
                            REQ,
                            LOGIN,
                            OPTIONS_MASK = 0x3f
                        } */

                        // Any response other than NOT_SUP means the server supports encryption.
                        serverSupportsEncryption = serverOption != EncryptionOptions.NOT_SUP;

                        _encryptionOption = NegotiateEncryptionOption(_encryptionOption, serverOption);
                        break;

                    case (int)PreLoginOptions.INSTANCE:
                        byte ERROR_INST = 0x1;
                        byte instanceResult = payload[dataOffset];

                        if (instanceResult == ERROR_INST)
                        {
                            // Check if server says ERROR_INST. That either means the cached info
                            // we used to connect is not valid or we connected to a named instance
                            // listening on default params.
                            return PreLoginHandshakeStatus.InstanceFailure;
                        }

                        break;

                    case (int)PreLoginOptions.MARS:
                        marsCapable = (payload[dataOffset] == 0 ? false : true);

                        Debug.Assert(payload[dataOffset] == 0 || payload[dataOffset] == 1, "Value for Mars PreLoginHandshake option not equal to 1 or 0!");
                        break;

                    case (int)PreLoginOptions.FEDAUTHREQUIRED:
                        // Only 0x00 and 0x01 are accepted values from the server.
                        if (payload[dataOffset] != 0x00 && payload[dataOffset] != 0x01)
                        {
                            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                                "Server sent an unexpected value for FedAuthRequired PreLogin Option. Value was {1}.", ObjectID, (int)payload[dataOffset]);
                            throw SQL.ParsingErrorValue(ParsingErrorState.FedAuthRequiredPreLoginResponseInvalidValue, (int)payload[dataOffset]);
                        }

                        // We must NOT use the response for the FEDAUTHREQUIRED PreLogin option, if the connection string option
                        // was not using the new Authentication keyword or in other words, if Authentication=NotSpecified
                        // Or an access token was supplied (AccessToken/AccessTokenCallback), which means token-based authentication is used.
                        if ((_connHandler.ConnectionOptions != null
                            && _connHandler.ConnectionOptions.Authentication != SqlAuthenticationMethod.NotSpecified)
                            || _connHandler.IsAccessTokenProvided)
                        {
                            fedAuthRequired = payload[dataOffset] == 0x01 ? true : false;
                        }
                        break;

                    case (int)PreLoginOptions.THREADID:
                    case (int)PreLoginOptions.TRACEID:
                    default:
                        // The client does not use the value of this option, and skips options it
                        // does not recognize. The header has already been validated above.
                        break;
                }

                if (offset < payload.Length)
                {
                    option = payload[offset++];
                }
                else
                {
                    break;
                }
            }

            if (!terminatorFound || describedBytes != payload.Length)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|ERR> {0}, " +
                    "PreLogin options describe {1} bytes but the response length is {2}. " +
                    "Terminator found: {3}.",
                    ObjectID, describedBytes, payload.Length, terminatorFound);
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, payload.Length);
            }

            bool tlsNegotiated = _encryptionOption == EncryptionOptions.ON ||
                _encryptionOption == EncryptionOptions.LOGIN;
            bool validateServerCertificate = !trustServerCert && !string.IsNullOrEmpty(serverCertificateFilename);

            // An explicit pin requires TLS, even when Encrypt=Optional. Strict already
            // validated the certificate in its TLS-first handshake.
            if ((tlsNegotiated && !serverSupportsEncryption) ||
                (!tlsFirst && !tlsNegotiated && validateServerCertificate))
            {
                _physicalStateObj.AddError(new SqlError(TdsEnums.ENCRYPTION_NOT_SUPPORTED, (byte)0x00, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.EncryptionNotSupportedByServer(), "", 0));
                _physicalStateObj.Dispose();
                ThrowExceptionAndWarning(_physicalStateObj);
            }

            if (tlsNegotiated)
            {
                // Configured pins apply to login-only TLS as well as full-session TLS.
                bool shouldValidateServerCert = (_encryptionOption == EncryptionOptions.ON && !trustServerCert) ||
                    (_connHandler.IsAccessTokenProvided && !trustServerCert) ||
                    validateServerCertificate;

                uint info = (shouldValidateServerCert ? TdsEnums.SNI_SSL_VALIDATE_CERTIFICATE : 0)
                    | TdsEnums.SNI_SSL_USE_SCHANNEL_CACHE;

                _physicalStateObj.EnsureNoUnreadDataBeforeTls();

                // The pre-login response selected the mode; record it before the TLS handshake.
                _connHandler?.EncryptionInfoAccumulator?.Mode = GetEncryptionMode(_encryptionOption);
                EnableSsl(info, encrypt, integratedSecurity, serverCertificateFilename);
            }
            else if (encrypt != SqlConnectionEncryptOption.Strict)
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "<sc.TdsParser.ConsumePreLoginHandshake|INFO> {0}, " +
                    "No TLS was negotiated. PreLogin encryption option present: {1}. Server supports encryption: {2}.",
                    ObjectID, encryptionOptionPresent, serverSupportsEncryption);

                // No TLS on this connection: either the server does not support encryption with
                // Encrypt=Optional, or the client OS does not support encryption. In Strict mode TLS
                // was already established (and recorded) before pre-login.
                _connHandler?.EncryptionInfoAccumulator?.Mode = GetEncryptionMode(_encryptionOption);
            }

            return PreLoginHandshakeStatus.Successful;
        }

        internal void TdsLogin(
            SqlLogin rec,
            TdsEnums.FeatureExtension requestedFeatures,
            SessionData recoverySessionData,
            FederatedAuthenticationFeatureExtensionData fedAuthFeatureExtensionData,
            SqlConnectionEncryptOption encrypt)
        {
            _physicalStateObj.SetTimeoutSeconds(rec.timeout);

            Debug.Assert(recoverySessionData == null || (requestedFeatures & TdsEnums.FeatureExtension.SessionRecovery) != 0, "Recovery session data without session recovery feature request");
            Debug.Assert(TdsEnums.MAXLEN_HOSTNAME >= rec.hostName.Length, "_workstationId.Length exceeds the max length for this value");

            Debug.Assert(!(rec.useSSPI && _connHandler._fedAuthRequired), "Cannot use SSPI when server has responded 0x01 for FedAuthRequired PreLogin Option.");
            Debug.Assert(!rec.useSSPI || (requestedFeatures & TdsEnums.FeatureExtension.FedAuth) == 0, "Cannot use both SSPI and FedAuth");
            Debug.Assert(fedAuthFeatureExtensionData == null || (requestedFeatures & TdsEnums.FeatureExtension.FedAuth) != 0, "fedAuthFeatureExtensionData provided without fed auth feature request");
            Debug.Assert(fedAuthFeatureExtensionData != null || (requestedFeatures & TdsEnums.FeatureExtension.FedAuth) == 0, "Fed Auth feature requested without specifying fedAuthFeatureExtensionData.");

            Debug.Assert(rec.userName == null || (rec.userName != null && TdsEnums.MAXLEN_CLIENTID >= rec.userName.Length), "_userID.Length exceeds the max length for this value");
            Debug.Assert(rec.credential == null || (rec.credential != null && TdsEnums.MAXLEN_CLIENTID >= rec.credential.UserId.Length), "_credential.UserId.Length exceeds the max length for this value");

            Debug.Assert(rec.password == null || (rec.password != null && TdsEnums.MAXLEN_CLIENTSECRET >= rec.password.Length), "_password.Length exceeds the max length for this value");
            Debug.Assert(rec.credential == null || (rec.credential != null && TdsEnums.MAXLEN_CLIENTSECRET >= rec.credential.Password.Length), "_credential.Password.Length exceeds the max length for this value");

            Debug.Assert(rec.credential != null || rec.userName != null || rec.password != null, "cannot mix the new secure password system and the connection string based password");
            Debug.Assert(rec.newSecurePassword != null || rec.newPassword != null, "cannot have both new secure change password and string based change password");
            Debug.Assert(TdsEnums.MAXLEN_APPNAME >= rec.applicationName.Length, "_applicationName.Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_SERVERNAME >= rec.serverName.Length, "_dataSource.Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_LANGUAGE >= rec.language.Length, "_currentLanguage .Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_DATABASE >= rec.database.Length, "_initialCatalog.Length exceeds the max length for this value");
            Debug.Assert(TdsEnums.MAXLEN_ATTACHDBFILE >= rec.attachDBFilename.Length, "_attachDBFileName.Length exceeds the max length for this value");

            Debug.Assert(_connHandler != null, "SqlConnectionInternalTds handler can not be null at this point.");
            _connHandler!.TimeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.LoginBegin);
            _connHandler.TimeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.ProcessConnectionAuth);

            // get the password up front to use in sspi logic below
            byte[] encryptedPassword = null;
            byte[] encryptedChangePassword = null;
            int encryptedPasswordLengthInBytes;
            int encryptedChangePasswordLengthInBytes;
            bool useFeatureExt = (requestedFeatures != TdsEnums.FeatureExtension.None);

            string userName;

            if (rec.credential != null)
            {
                userName = rec.credential.UserId;
                encryptedPasswordLengthInBytes = rec.credential.Password.Length * 2;
            }
            else
            {
                userName = rec.userName;
                encryptedPassword = TdsParserStaticMethods.ObfuscatePassword(rec.password);
                encryptedPasswordLengthInBytes = encryptedPassword.Length;  // password in clear text is already encrypted and its length is in byte
            }

            if (rec.newSecurePassword != null)
            {
                encryptedChangePasswordLengthInBytes = rec.newSecurePassword.Length * 2;
            }
            else
            {
                encryptedChangePassword = TdsParserStaticMethods.ObfuscatePassword(rec.newPassword);
                encryptedChangePasswordLengthInBytes = encryptedChangePassword.Length;
            }

            // set the message type
            _physicalStateObj._outputMessageType = TdsEnums.MT_LOGIN7;

            // length in bytes
            int length = TdsEnums.SQL2005_LOG_REC_FIXED_LEN;

            // Obtain the client interface name.
            string clientInterfaceName = DbConnectionStringDefaults.ApplicationName;
            Debug.Assert(clientInterfaceName.Length <= TdsEnums.MAXLEN_CLIENTINTERFACE);

            // add up variable-len portions (multiply by 2 for byte len of char strings)
            checked
            {
                length += (rec.hostName.Length + rec.applicationName.Length +
                            rec.serverName.Length + clientInterfaceName.Length +
                            rec.language.Length + rec.database.Length +
                            rec.attachDBFilename.Length) * 2;
                if (useFeatureExt)
                {
                    length += 4;
                }
            }

            // allocate memory for SSPI variables
            ArrayBufferWriter<byte> sspiWriter = null;

            try
            {
                // only add lengths of password and username if not using SSPI or requesting federated authentication info
                if (!rec.useSSPI && !(_connHandler._federatedAuthenticationInfoRequested || _connHandler._federatedAuthenticationRequested))
                {
                    checked
                    {
                        length += (userName.Length * 2) + encryptedPasswordLengthInBytes
                        + encryptedChangePasswordLengthInBytes;
                    }
                }
                else
                {
                    if (rec.useSSPI)
                    {
                        sspiWriter = ObjectPools.BufferWriter.Rent();

                        // Call helper function for SSPI data and actual length.
                        // Since we don't have SSPI data from the server, send null for the
                        // byte[] buffer and 0 for the int length.
                        Debug.Assert(SniContext.Snix_Login == _physicalStateObj.SniContext, $"Unexpected SniContext. Expecting Snix_Login, actual value is '{_physicalStateObj.SniContext}'");
                        _physicalStateObj.SniContext = SniContext.Snix_LoginSspi;
                        _authenticationProvider.WriteSSPIContext(ReadOnlySpan<byte>.Empty, sspiWriter);

                        _physicalStateObj.SniContext = SniContext.Snix_Login;

                        checked
                        {
                            length += (int)sspiWriter.WrittenCount;
                        }
                    }
                }

                int feOffset = length;
                // Capture the payload once so the length reserved below and the
                // bytes written by WriteLoginData can never disagree.
                ReadOnlyMemory<byte> userAgent = UserAgent.GetUcs2Bytes(rec.appId);
                // calculate and reserve the required bytes for the featureEx
                length = ApplyFeatureExData(
                    requestedFeatures,
                    recoverySessionData,
                    fedAuthFeatureExtensionData,
                    userAgent,
                    useFeatureExt,
                    length
                    );

                WriteLoginData(rec,
                               requestedFeatures,
                               recoverySessionData,
                               fedAuthFeatureExtensionData,
                               encrypt,
                               encryptedPassword,
                               encryptedChangePassword,
                               encryptedPasswordLengthInBytes,
                               encryptedChangePasswordLengthInBytes,
                               useFeatureExt,
                               userName,
                               length,
                               feOffset,
                               clientInterfaceName,
                               sspiWriter is { } ? sspiWriter.WrittenSpan : ReadOnlySpan<byte>.Empty,
                               userAgent);
            }
            finally
            {
                if (sspiWriter is not null)
                {
                    ObjectPools.BufferWriter.Return(sspiWriter);
                }
            }

            _physicalStateObj.WritePacket(TdsEnums.HARDFLUSH);
            _physicalStateObj.ResetSecurePasswordsInformation();     // Password information is needed only from Login process; done with writing login packet and should clear information
            _physicalStateObj.HasPendingData = true;
            _physicalStateObj._messageStatus = 0;
        }

#nullable enable
        internal void ProcessSSPI(int receivedLength)
        {
            if (_authenticationProvider is null)
            {
                ThrowCorruptedTdsStream();
            }

            SniContext outerContext = _physicalStateObj.SniContext;
            _physicalStateObj.SniContext = SniContext.Snix_ProcessSspi;

            // allocate received buffer based on length from SSPI message
            byte[] receivedBuff = ArrayPool<byte>.Shared.Rent(receivedLength);

            try
            {
                // read SSPI data received from server
                Debug.Assert(_physicalStateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                TdsOperationStatus result = _physicalStateObj.TryReadByteArray(receivedBuff, receivedLength);
                if (result != TdsOperationStatus.Done)
                {
                    throw SQL.SynchronousCallMayNotPend();
                }

                // allocate send buffer and initialize length
                var writer = ObjectPools.BufferWriter.Rent();

                try
                {
                    // make call for SSPI data
                    _authenticationProvider!.WriteSSPIContext(receivedBuff.AsSpan(0, receivedLength), writer);

                    // DO NOT SEND LENGTH - TDS DOC INCORRECT!  JUST SEND SSPI DATA!
                    _physicalStateObj.WriteByteSpan(writer.WrittenSpan);

                }
                finally
                {
                    ObjectPools.BufferWriter.Return(writer);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(receivedBuff, clearArray: true);
            }

            // set message type so server knows its a SSPI response
            _physicalStateObj._outputMessageType = TdsEnums.MT_SSPI;

            // send to server
            _physicalStateObj.WritePacket(TdsEnums.HARDFLUSH);
            _physicalStateObj.SniContext = outerContext;
        }
#nullable disable

        internal void Deactivate(bool connectionIsDoomed)
        {
            // Called when the connection that owns us is deactivated.
            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.Deactivate|ADV> {0} deactivating", ObjectID);
            if (SqlClientEventSource.Log.IsStateDumpEnabled())
            {
                SqlClientEventSource.Log.StateDumpEvent("<sc.TdsParser.Deactivate|STATE> {0} {1}", ObjectID, TraceString());
            }

            if (MARSOn)
            {
                _sessionPool.Deactivate();
            }

            Debug.Assert(connectionIsDoomed || _pendingTransaction == null, "pending transaction at disconnect?");

            if (!connectionIsDoomed && _physicalStateObj != null)
            {
                if (_physicalStateObj.HasPendingData)
                {
                    DrainData(_physicalStateObj);
                }

                if (_physicalStateObj.HasOpenResult)
                { // SQL BU DT 383773 - need to decrement openResultCount for all pending operations.
                    _physicalStateObj.DecrementOpenResultCount();
                }
            }

            // Any active, non-distributed transaction must be rolled back.  We
            // need to wait for distributed transactions to be completed by the
            // transaction manager -- we don't want to automatically roll them
            // back.
            //
            // Note that when there is a transaction delegated to this connection,
            // we will defer the deactivation of this connection until the
            // transaction manager completes the transaction.
            SqlInternalTransaction currentTransaction = CurrentTransaction;

            if (currentTransaction != null && currentTransaction.HasParentTransaction)
            {
                currentTransaction.CloseFromConnection();
                Debug.Assert(CurrentTransaction == null, "rollback didn't clear current transaction?");
            }

            Statistics = null; // must come after CleanWire or we won't count the stuff that happens there...
        }

        // Used to close the connection and then free the memory allocated for the netlib connection.
        internal void Disconnect()
        {
            if (_sessionPool != null)
            {
                // MARSOn may be true, but _sessionPool not yet created
                _sessionPool.Dispose();
            }

            // Can close the connection if its open or broken
            if (_state != TdsParserState.Closed)
            {
                //benign assert - the user could close the connection before consuming all the data
                //Debug.Assert(_physicalStateObj._inBytesUsed == _physicalStateObj._inBytesRead && _physicalStateObj._outBytesUsed == _physicalStateObj._inputHeaderLen, "TDSParser closed with data not fully sent or consumed.");

                _state = TdsParserState.Closed;

                try
                {
                    // If the _physicalStateObj has an owner, we will delay the disposal until the owner is finished with it
                    if (!_physicalStateObj.HasOwner)
                    {
                        _physicalStateObj.SniContext = SniContext.Snix_Close;
#if DEBUG
                        _physicalStateObj.InvalidateDebugOnlyCopyOfSniContext();
#endif
                        _physicalStateObj.Dispose();
                    }
                    else
                    {
                        // Remove the "initial" callback (this will allow the stateObj to be GC collected if need be)
                        _physicalStateObj.DecrementPendingCallbacks(false);
                    }

                    // Not allocated until MARS is actually enabled in SNI.
                    if (_pMarsPhysicalConObj != null)
                    {
                        _pMarsPhysicalConObj.Dispose();
                    }
                }
                finally
                {
                    _pMarsPhysicalConObj = null;
                }
            }

            _resetConnectionEvent?.Dispose();
            _resetConnectionEvent = null;

            _defaultEncoding = null;
            _defaultCollation = null;
        }

        // Fires a single InfoMessageEvent
        private void FireInfoMessageEvent(SqlConnection connection, SqlCommand command, TdsParserStateObject stateObj, SqlError error)
        {
            string serverVersion = null;

            Debug.Assert(connection != null && _connHandler.Connection == connection);

            if (_state == TdsParserState.OpenLoggedIn)
            {
                serverVersion = _connHandler.ServerVersion;
            }

            SqlErrorCollection sqlErs = new SqlErrorCollection();

            sqlErs.Add(error);

            SqlException exc = SqlException.CreateException(sqlErs, serverVersion, _connHandler, innerException: null, batchCommand: command?.GetCurrentBatchCommand());

            bool notified;
            connection.OnInfoMessage(new SqlInfoMessageEventArgs(exc), out notified);
            if (notified)
            {
                // observable side-effects, no retry
                stateObj._syncOverAsync = true;
            }
            return;
        }

        internal void DisconnectTransaction(SqlInternalTransaction internalTransaction)
        {
            Debug.Assert(_currentTransaction != null && _currentTransaction == internalTransaction, "disconnecting different transaction");

            if (_currentTransaction != null && _currentTransaction == internalTransaction)
            {
                _currentTransaction = null;
            }
        }

        internal void RollbackOrphanedAPITransactions()
        {
            // Any active, non-distributed transaction must be rolled back.
            SqlInternalTransaction currentTransaction = CurrentTransaction;

            if (currentTransaction != null && currentTransaction.HasParentTransaction && currentTransaction.IsOrphaned)
            {
                currentTransaction.CloseFromConnection();
                Debug.Assert(CurrentTransaction == null, "rollback didn't clear current transaction?");
            }
        }

        internal void ThrowExceptionAndWarning(TdsParserStateObject stateObj, SqlCommand command = null, bool callerHasConnectionLock = false, bool asyncClose = false)
        {
            Debug.Assert(!callerHasConnectionLock || _connHandler._parserLock.ThreadMayHaveLock, "Caller claims to have lock, but connection lock is not taken");

            SqlException exception = null;
            bool breakConnection;

            // This function should only be called when there was an error or warning.  If there aren't any
            // errors, the handler will be called for the warning(s).  If there was an error, the warning(s) will
            // be copied to the end of the error collection so that the user may see all the errors and also the
            // warnings that occurred.
            // can be deleted)
            //_errorAndWarningsLock lock is implemented inside GetFullErrorAndWarningCollection
            SqlErrorCollection temp = stateObj.GetFullErrorAndWarningCollection(out breakConnection);

            Debug.Assert(temp != null, "TdsParser::ThrowExceptionAndWarning: null errors collection!");
            Debug.Assert(temp.Count > 0, "TdsParser::ThrowExceptionAndWarning called with no exceptions or warnings!");
            if (temp.Count == 0)
            {
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.ThrowExceptionAndWarning|ERR> Potential multi-threaded misuse of connection, unexpectedly empty warnings/errors under lock {0}", ObjectID);
            }
            Debug.Assert(_connHandler != null, "TdsParser::ThrowExceptionAndWarning called with null connectionHandler!");

            // Don't break the connection if it is already closed
            breakConnection &= (TdsParserState.Closed != _state);
            if (breakConnection)
            {
#if NETFRAMEWORK
                if ((_state == TdsParserState.OpenNotLoggedIn) && (_connHandler.ConnectionOptions.TransparentNetworkIPResolution || _connHandler.MultiSubnetFailover || _loginWithFailover) && (temp.Count == 1) && ((temp[0].Number == TdsEnums.TIMEOUT_EXPIRED) || (temp[0].Number == TdsEnums.SNI_WAIT_TIMEOUT)))
#else
                if ((_state == TdsParserState.OpenNotLoggedIn) && (_connHandler.MultiSubnetFailover || _loginWithFailover) && (temp.Count == 1) && ((temp[0].Number == TdsEnums.TIMEOUT_EXPIRED) || (temp[0].Number == TdsEnums.SNI_WAIT_TIMEOUT)))
#endif
                {
                    // DevDiv2 Bug 459546: With "MultiSubnetFailover=yes" in the Connection String, SQLClient incorrectly throws a Timeout using shorter time slice (3-4 seconds), not honoring the actual 'Connect Timeout'
                    // http://vstfdevdiv:8080/DevDiv2/DevDiv/_workitems/edit/459546
                    // For Multisubnet Failover we slice the timeout to make reconnecting faster (with the assumption that the server will not failover instantaneously)
                    // However, when timeout occurs we need to not doom the internal connection and also to mark the TdsParser as closed such that the login will be will retried
                    breakConnection = false;
                    Disconnect();
                }
                else
                {
                    _state = TdsParserState.Broken;
                }
            }

            if (temp != null && temp.Count > 0)
            {
                // Construct the exception now that we've collected all the errors
                string serverVersion = null;
                if (_state == TdsParserState.OpenLoggedIn)
                {
                    serverVersion = _connHandler.ServerVersion;
                }

                if (temp.Count == 1 && temp[0].Exception != null)
                {
                    exception = SqlException.CreateException(temp, serverVersion, _connHandler, temp[0].Exception, command?.GetBatchCommand(temp[0].BatchIndex));
                }
                else
                {
                    SqlBatchCommand batchCommand = null;
                    if (temp[0]?.BatchIndex is var index and >= 0 && command is not null)
                    {
                        batchCommand = command.GetBatchCommand(index.Value);
                    }
                    exception = SqlException.CreateException(temp, serverVersion, _connHandler, innerException: null, batchCommand: batchCommand);
                }
            }

            if (exception != null)
            {
                if (breakConnection)
                {
                    // report exception to pending async operation
                    // before OnConnectionClosed overrides the exception
                    // due to connection close notification through references
                    TaskCompletionSource<object> taskSource = stateObj._networkPacketTaskSource;
                    if (taskSource != null)
                    {
                        taskSource.TrySetException(ADP.ExceptionWithStackTrace(exception));
                    }
                }

                if (asyncClose)
                {
                    // Wait until we have the parser lock, then try to close
                    SqlConnectionInternal connHandler = _connHandler;
                    Action<Action> wrapCloseAction = closeAction =>
                    {
                        Task.Factory.StartNew(() =>
                        {
                            connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                            connHandler.ThreadHasParserLockForClose = true;
                            try
                            {
                                closeAction();
                            }
                            finally
                            {
                                connHandler.ThreadHasParserLockForClose = false;
                                connHandler._parserLock.Release();
                            }
                        });
                    };

                    _connHandler.OnError(exception, breakConnection, wrapCloseAction);
                }
                else
                {
                    // Let close know that we already have the _parserLock
                    bool threadAlreadyHadParserLockForClose = _connHandler.ThreadHasParserLockForClose;
                    if (callerHasConnectionLock)
                    {
                        _connHandler.ThreadHasParserLockForClose = true;
                    }
                    try
                    {
                        // the following handler will throw an exception or generate a warning event
                        _connHandler.OnError(exception, breakConnection);
                    }
                    finally
                    {
                        if (callerHasConnectionLock)
                        {
                            _connHandler.ThreadHasParserLockForClose = threadAlreadyHadParserLockForClose;
                        }
                    }
                }
            }
        }

        internal SqlError ProcessSNIError(TdsParserStateObject stateObj)
        {
            using SqlClientEventScope _ = SqlClientEventScope.Create(nameof(TdsParser));
#if DEBUG
            // There is an exception here for MARS as its possible that another thread has closed the connection just as we see an error
            Debug.Assert(SniContext.Undefined != stateObj.DebugOnlyCopyOfSniContext || ((_fMARS) && ((_state == TdsParserState.Closed) || (_state == TdsParserState.Broken))), "SniContext must not be None");
#endif
            TdsParserStateObject.SniErrorDetails details = stateObj.GetErrorDetails();

            if (details.SniErrorNumber != 0)
            {
                // handle special SNI error codes that are converted into exception which is not a SqlException.
                switch (details.SniErrorNumber)
                {
                    case SniErrors.MultiSubnetFailoverWithMoreThan64IPs:
                        // Connecting with the MultiSubnetFailover connection option to a SQL Server instance configured with more than 64 IP addresses is not supported.
                        SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError|ERR|ADV> Connecting with the MultiSubnetFailover connection option to a SQL Server instance configured with more than 64 IP addresses is not supported.");
                        throw SQL.MultiSubnetFailoverWithMoreThan64IPs();

                    case SniErrors.MultiSubnetFailoverWithInstanceSpecified:
                        // Connecting to a named SQL Server instance using the MultiSubnetFailover connection option is not supported.
                        SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError|ERR|ADV> Connecting to a named SQL Server instance using the MultiSubnetFailover connection option is not supported.");
                        throw SQL.MultiSubnetFailoverWithInstanceSpecified();

                    case SniErrors.MultiSubnetFailoverWithNonTcpProtocol:
                        // Connecting to a SQL Server instance using the MultiSubnetFailover connection option is only supported when using the TCP protocol.
                        SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError|ERR|ADV> Connecting to a SQL Server instance using the MultiSubnetFailover connection option is only supported when using the TCP protocol.");
                        throw SQL.MultiSubnetFailoverWithNonTcpProtocol();
                }
            }
            // continue building SqlError instance

            // details.ErrorMessage is null terminated with garbage beyond that, since fixed length
            // PInvoke code automatically sets the length of the string for us, so no need to look for \0
            string errorMessage = details.ErrorMessage ?? string.Empty;

            /*  Format SNI errors and add Context Information
             *
             *  General syntax is:
             *  <sqlclient message>
             *  (provider:<SNIx provider>, error: <SNIx error code> - <SNIx error message>)
             *
             * errorMessage | sniError |
             * -------------------------------------------
             * ==null       | x        | must never happen
             * !=null       | != 0     | retrieve corresponding errorMessage from resources
             * !=null       | == 0     | replace text left of errorMessage
            */

#if NET
            if (LocalAppContextSwitches.UseManagedNetworking)
            {
                Debug.Assert(!string.IsNullOrEmpty(details.ErrorMessage) || details.SniErrorNumber != 0, "Empty error message received from SNI");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Error message received from SNI. Error Message = {0}, SNI Error Number ={1}", details.ErrorMessage, details.SniErrorNumber);
            }
            else
#endif
            {
                Debug.Assert(!string.IsNullOrEmpty(details.ErrorMessage), "Empty error message received from SNI");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Error message received from SNI. Error Message = {0}", details.ErrorMessage);
            }

            string sqlContextInfo = StringsHelper.GetResourceString(stateObj.SniContext.ToString());
            string providerRid = $"SNI_PN{details.Provider}";
            string providerName = StringsHelper.GetResourceString(providerRid);
            Debug.Assert(!string.IsNullOrEmpty(providerName), $"invalid providerResourceId '{providerRid}'");
            int win32ErrorCode = details.NativeError;

            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > SNI Native Error Code = {0}", win32ErrorCode);
            if (details.SniErrorNumber == 0)
            {
                // Provider error. The message from provider is preceded with non-localizable info from SNI
                // strip provider info from SNI
                //
                int iColon = errorMessage.IndexOf(':');
                // TODO(GH-3604): Fix this failing assertion.
                // Debug.Assert(0 <= iColon, "':' character missing in sni errorMessage");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > ':' character missing in sni errorMessage. Error Message index of ':' = {0}", iColon);
                // TODO(GH-3604): Fix this failing assertion.
                // Debug.Assert(errorMessage.Length > iColon + 1 && errorMessage[iColon + 1] == ' ', "Expecting a space after the ':' character");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Expecting a space after the ':' character. Error Message Length = {0}", errorMessage.Length);

                // extract the message excluding the colon and trailing cr/lf chars
                if (0 <= iColon)
                {
                    int len = errorMessage.Length;
                    len -= Environment.NewLine.Length; // exclude newline sequence
                    iColon += 2;  // skip over ": " sequence
                    len -= iColon;
                    /*
                        The error message should come back in the following format: "TCP Provider: MESSAGE TEXT"
                        Fix Bug 370686, if the message is received on a Win9x OS, the error message will not contain MESSAGE TEXT
                        per Bug: 269574.  If we get a errormessage with no message text, just return the entire message otherwise
                        return just the message text.
                    */
                    if (len > 0)
                    {
                        errorMessage = errorMessage.Substring(iColon, len);
                    }
                }
            }
            else
            {
#if NET
                if (LocalAppContextSwitches.UseManagedNetworking)
                {
                    // SNI error. Append additional error message info if available and hasn't been included.
                    string sniLookupMessage = SQL.GetSNIErrorMessage(details.SniErrorNumber);
                    errorMessage = (string.IsNullOrEmpty(errorMessage) || errorMessage.Contains(sniLookupMessage))
                                    ? sniLookupMessage
                                    : (sniLookupMessage + ": " + errorMessage);
                }
                else
#endif
                {
                    // SNI error. Replace the entire message.
                    errorMessage = SQL.GetSNIErrorMessage(details.SniErrorNumber);

                    // If its a LocalDB error, then nativeError actually contains a LocalDB-specific error code, not a win32 error code
                    if (details.SniErrorNumber == SniErrors.LocalDBErrorCode)
                    {
                        errorMessage += LocalDbApi.GetLocalDbMessage(details.NativeError);
                        win32ErrorCode = 0;
                    }
                    SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Extracting the latest exception from native SNI. errorMessage: {0}", errorMessage);
                }
            }
            errorMessage = string.Format("{0} (provider: {1}, error: {2} - {3})",
                sqlContextInfo, providerName, (int)details.SniErrorNumber, errorMessage);

            SqlClientEventSource.Log.TryAdvancedTraceErrorEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > SNI Error Message. Native Error = {0}, Line Number ={1}, Function ={2}, Exception ={3}, Server = {4}",
                    details.NativeError, (int)details.LineNumber, details.Function, details.Exception, _server);

            return new SqlError(infoNumber: details.NativeError, errorState: 0x00, TdsEnums.FATAL_ERROR_CLASS, _server,
#if NET
                                errorMessage, details.Function, (int)details.LineNumber, win32ErrorCode: details.NativeError, details.Exception);
#else
                                errorMessage, details.Function, (int)details.LineNumber, win32ErrorCode: win32ErrorCode);
#endif
        }

        internal void CheckResetConnection(TdsParserStateObject stateObj)
        {
            if (_fResetConnection && !stateObj._fResetConnectionSent)
            {
                Debug.Assert(stateObj._outputPacketNumber == 1 || stateObj._outputPacketNumber == 2, "In ResetConnection logic unexpectedly!");
                try
                {
                    if (_fMARS && !stateObj._fResetEventOwned)
                    {
                        // If using Async & MARS and we do not own ResetEvent - grab it.  We need to not grab lock here
                        // for case where multiple packets are sent to server from one execute.
                        stateObj._fResetEventOwned = _resetConnectionEvent.WaitOne(stateObj.GetTimeoutRemaining(), exitContext: false);

                        if (stateObj._fResetEventOwned)
                        {
                            if (stateObj.TimeoutHasExpired)
                            {
                                // We didn't timeout on the WaitOne, but we timed out by the time we decremented stateObj._timeRemaining.
                                stateObj._fResetEventOwned = !_resetConnectionEvent.Set();
                                stateObj.TimeoutTime = 0;
                            }
                        }

                        if (!stateObj._fResetEventOwned)
                        {
                            // We timed out waiting for ResetEvent.  Throw timeout exception and reset
                            // the buffer.  Nothing else to do since we did not actually send anything
                            // to the server.
                            stateObj.ResetBuffer();
                            Debug.Assert(_connHandler != null, "SqlConnectionInternalTds handler can not be null at this point.");
                            stateObj.AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, (byte)0x00, TdsEnums.MIN_ERROR_CLASS, _server, _connHandler.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));
                            Debug.Assert(_connHandler._parserLock.ThreadMayHaveLock, "Thread is writing without taking the connection lock");
                            ThrowExceptionAndWarning(stateObj, callerHasConnectionLock: true);
                        }
                    }

                    if (_fResetConnection)
                    {
                        // Check again to see if we need to send reset.

                        Debug.Assert(!stateObj._fResetConnectionSent, "Unexpected state for sending reset connection");

                        if (_fPreserveTransaction)
                        {
                            // if we are reseting, set bit in header by or'ing with other value
                            stateObj._outBuff[1] = (byte)(stateObj._outBuff[1] | TdsEnums.ST_RESET_CONNECTION_PRESERVE_TRANSACTION);
                        }
                        else
                        {
                            // if we are reseting, set bit in header by or'ing with other value
                            stateObj._outBuff[1] = (byte)(stateObj._outBuff[1] | TdsEnums.ST_RESET_CONNECTION);
                        }

                        if (!_fMARS)
                        {
                            _fResetConnection = false; // If not MARS, can turn off flag now.
                            _fPreserveTransaction = false;
                        }
                        else
                        {
                            stateObj._fResetConnectionSent = true; // Otherwise set flag so we don't resend on multiple packet execute.
                        }
                    }
                    else if (_fMARS && stateObj._fResetEventOwned)
                    {
                        Debug.Assert(!stateObj._fResetConnectionSent, "Unexpected state on WritePacket ResetConnection");

                        // Another execution already sent the reset; release the event acquired
                        // by this execution.
                        stateObj._fResetEventOwned = !_resetConnectionEvent.Set();
                        Debug.Assert(!stateObj._fResetEventOwned, "Invalid AutoResetEvent state!");
                    }
                }
                catch (Exception)
                {
                    if (_fMARS && stateObj._fResetEventOwned)
                    {
                        // Release the MARS reset event if this execution owns it.
                        stateObj._fResetConnectionSent = false;
                        stateObj._fResetEventOwned = !_resetConnectionEvent.Set();
                        Debug.Assert(!stateObj._fResetEventOwned, "Invalid AutoResetEvent state!");
                    }

                    throw;
                }
            }
#if DEBUG
            else
            {
                Debug.Assert(!_fResetConnection ||
                             (_fResetConnection && stateObj._fResetConnectionSent && stateObj._fResetEventOwned),
                             "Unexpected state on else ResetConnection block in WritePacket");
            }
#endif
        }

        /// <summary>
        /// Serializes a 16 bit short to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized 16 bit short.</returns>
        internal byte[] SerializeShort(int v, TdsParserStateObject stateObj)
        {
            if (stateObj._bShortBytes == null)
            {
                stateObj._bShortBytes = new byte[2];
            }
            else
            {
                Debug.Assert(2 == stateObj._bShortBytes.Length);
            }

            byte[] bytes = stateObj._bShortBytes;
            int current = 0;
            bytes[current++] = (byte)(v & 0xff);
            bytes[current++] = (byte)((v >> 8) & 0xff);
            return bytes;
        }

        /// <summary>
        /// Writes a 16 bit short to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteShort(int v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + 2) > stateObj._outBuff.Length)
            {
                // if all of the short doesn't fit into the buffer
                stateObj.WriteByte((byte)(v & 0xff));
                stateObj.WriteByte((byte)((v >> 8) & 0xff));
            }
            else
            {
                // all of the short fits into the buffer
                stateObj._outBuff[stateObj._outBytesUsed] = (byte)(v & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 1] = (byte)((v >> 8) & 0xff);
                stateObj._outBytesUsed += 2;
            }
        }

        /// <summary>
        /// Writes a 16 bit unsigned short to the wire.
        /// </summary>
        /// <param name="us">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteUnsignedShort(ushort us, TdsParserStateObject stateObj)
        {
            WriteShort((short)us, stateObj);
        }

        /// <summary>
        /// Serializes a Guid to the specified buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="buffer">The buffer to serialize to. The size of this buffer must be 16 bytes or larger.</param>
        private static void SerializeGuid(in Guid v, Span<byte> buffer)
        {
            Debug.Assert(buffer.Length >= GUID_SIZE);
#if NET
            v.TryWriteBytes(buffer, bigEndian: false, out _);
#else
            byte[] guidBytes = v.ToByteArray();
            guidBytes.AsSpan().CopyTo(buffer);
#endif
        }

        /// <summary>
        /// Writes a SqlGuid to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        private static void WriteGuid(in SqlGuid v, TdsParserStateObject stateObj)
        {
            Guid innerValue = v.IsNull ? Guid.Empty : v.Value;

            WriteGuid(in innerValue, stateObj);
        }

        /// <summary>
        /// Writes a Guid to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        private static void WriteGuid(in Guid v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + GUID_SIZE) > stateObj._outBuff.Length)
            {
                Span<byte> buffer = stackalloc byte[GUID_SIZE];

                SerializeGuid(in v, buffer);
                // if all of the guid doesn't fit into the buffer
                for (int index = 0; index < buffer.Length; index++)
                {
                    stateObj.WriteByte(buffer[index]);
                }
            }
            else
            {
                // all of the guid fits into the buffer
                SerializeGuid(in v, stateObj._outBuff.AsSpan(stateObj._outBytesUsed, GUID_SIZE));
                stateObj._outBytesUsed += GUID_SIZE;
            }
        }

        /// <summary>
        /// Serializes an unsigned 32 bit integer to the returned buffer.
        /// </summary>
        /// <param name="i">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized unsigned 32 bit integer.</returns>
        internal byte[] SerializeUnsignedInt(uint i, TdsParserStateObject stateObj)
        {
            return SerializeInt((int)i, stateObj);
        }

        /// <summary>
        /// Writes an unsigned 32 bit integer to the wire.
        /// </summary>
        /// <param name="i">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteUnsignedInt(uint i, TdsParserStateObject stateObj)
        {
            WriteInt((int)i, stateObj);
        }

        /// <summary>
        /// Serializes a signed 32 bit integer to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized signed 32 bit integer.</returns>
        internal byte[] SerializeInt(int v, TdsParserStateObject stateObj)
        {
            if (stateObj._bIntBytes == null)
            {
                stateObj._bIntBytes = new byte[sizeof(int)];
            }
            else
            {
                Debug.Assert(sizeof(int) == stateObj._bIntBytes.Length);
            }

            BinaryPrimitives.WriteInt32LittleEndian(stateObj._bIntBytes, v);
            return stateObj._bIntBytes;
        }

        /// <summary>
        /// Writes a signed 32 bit integer to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteInt(int v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + 4) > stateObj._outBuff.Length)
            {
                Span<byte> buffer = stackalloc byte[sizeof(int)];

                BinaryPrimitives.WriteInt32LittleEndian(buffer, v);
                // if all of the int doesn't fit into the buffer
                for (int index = 0; index < sizeof(int); index++)
                {
                    stateObj.WriteByte(buffer[index]);
                }
            }
            else
            {
                // all of the int fits into the buffer
                BinaryPrimitives.WriteInt32LittleEndian(stateObj._outBuff.AsSpan(stateObj._outBytesUsed, sizeof(int)), v);
                stateObj._outBytesUsed += 4;
            }
        }

        /// <summary>
        /// Serializes a float to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <returns>The serialized float.</returns>
        internal byte[] SerializeFloat(float v)
        {
            if (Single.IsInfinity(v) || Single.IsNaN(v))
            {
                throw ADP.ParameterValueOutOfRange(v.ToString());
            }

            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, BitConverterCompatible.SingleToInt32Bits(v));
            return bytes;
        }

        /// <summary>
        /// Writes a float to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteFloat(float v, TdsParserStateObject stateObj)
        {
            Span<byte> bytes = stackalloc byte[sizeof(float)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, BitConverterCompatible.SingleToInt32Bits(v));
            stateObj.WriteByteSpan(bytes);
        }

        /// <summary>
        /// Serializes a signed 64 bit long to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized signed 64 bit long.</returns>
        internal byte[] SerializeLong(long v, TdsParserStateObject stateObj)
        {
            int current = 0;
            if (stateObj._bLongBytes == null)
            {
                stateObj._bLongBytes = new byte[8];
            }

            byte[] bytes = stateObj._bLongBytes;
            Debug.Assert(8 == bytes.Length, "Cached buffer has wrong size");

            bytes[current++] = (byte)(v & 0xff);
            bytes[current++] = (byte)((v >> 8) & 0xff);
            bytes[current++] = (byte)((v >> 16) & 0xff);
            bytes[current++] = (byte)((v >> 24) & 0xff);
            bytes[current++] = (byte)((v >> 32) & 0xff);
            bytes[current++] = (byte)((v >> 40) & 0xff);
            bytes[current++] = (byte)((v >> 48) & 0xff);
            bytes[current++] = (byte)((v >> 56) & 0xff);

            return bytes;
        }

        /// <summary>
        /// Writes a signed 64 bit long to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteLong(long v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + 8) > stateObj._outBuff.Length)
            {
                // if all of the long doesn't fit into the buffer
                for (int shiftValue = 0; shiftValue < sizeof(long) * 8; shiftValue += 8)
                {
                    stateObj.WriteByte((byte)((v >> shiftValue) & 0xff));
                }
            }
            else
            {
                // all of the long fits into the buffer
                // NOTE: We don't use a loop here for performance
                stateObj._outBuff[stateObj._outBytesUsed] = (byte)(v & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 1] = (byte)((v >> 8) & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 2] = (byte)((v >> 16) & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 3] = (byte)((v >> 24) & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 4] = (byte)((v >> 32) & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 5] = (byte)((v >> 40) & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 6] = (byte)((v >> 48) & 0xff);
                stateObj._outBuff[stateObj._outBytesUsed + 7] = (byte)((v >> 56) & 0xff);
                stateObj._outBytesUsed += 8;
            }
        }

        /// <summary>
        /// Serializes the first <paramref name="length"/> bytes of a signed 64 bit long to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="length">The number of bytes to serialize.</param>
        /// <returns>The serialized signed 64 bit long.</returns>
        internal byte[] SerializePartialLong(long v, int length)
        {
            Debug.Assert(length <= 8, "Length specified is longer than the size of a long");
            Debug.Assert(length >= 0, "Length should not be negative");

            byte[] bytes = new byte[length];

            // all of the long fits into the buffer
            for (int index = 0; index < length; index++)
            {
                bytes[index] = (byte)((v >> (index * 8)) & 0xff);
            }

            return bytes;
        }

        /// <summary>
        /// Writes the first <paramref name="length"/> bytes of a signed 64 bit long to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="length">The number of bytes to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WritePartialLong(long v, int length, TdsParserStateObject stateObj)
        {
            Debug.Assert(length <= 8, "Length specified is longer than the size of a long");
            Debug.Assert(length >= 0, "Length should not be negative");

            if ((stateObj._outBytesUsed + length) > stateObj._outBuff.Length)
            {
                // if all of the long doesn't fit into the buffer
                for (int shiftValue = 0; shiftValue < length * 8; shiftValue += 8)
                {
                    stateObj.WriteByte((byte)((v >> shiftValue) & 0xff));
                }
            }
            else
            {
                // all of the long fits into the buffer
                for (int index = 0; index < length; index++)
                {
                    stateObj._outBuff[stateObj._outBytesUsed + index] = (byte)((v >> (index * 8)) & 0xff);
                }
                stateObj._outBytesUsed += length;
            }
        }

        /// <summary>
        /// Writes an unsigned 64 bit long to the wire.
        /// </summary>
        /// <param name="uv">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteUnsignedLong(ulong uv, TdsParserStateObject stateObj)
        {
            WriteLong((long)uv, stateObj);
        }

        /// <summary>
        /// Serializes a double to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <returns>The serialized double.</returns>
        internal byte[] SerializeDouble(double v)
        {
            if (double.IsInfinity(v) || double.IsNaN(v))
            {
                throw ADP.ParameterValueOutOfRange(v.ToString());
            }

            var bytes = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(v));
            return bytes;
        }

        /// <summary>
        /// Writes a double to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteDouble(double v, TdsParserStateObject stateObj)
        {
            Span<byte> bytes = stackalloc byte[sizeof(double)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(v));
            stateObj.WriteByteSpan(bytes);
        }

        internal void PrepareResetConnection(bool preserveTransaction)
        {
            _fResetConnection = true;
            _fPreserveTransaction = preserveTransaction;
        }

        internal bool Run(RunBehavior runBehavior, SqlCommand cmdHandler, SqlDataReader dataStream, BulkCopySimpleResultSet bulkCopyHandler, TdsParserStateObject stateObj)
        {
            bool syncOverAsync = stateObj._syncOverAsync;
            try
            {
                stateObj._syncOverAsync = true;

                bool dataReady;
                TdsOperationStatus result = TryRun(runBehavior, cmdHandler, dataStream, bulkCopyHandler, stateObj, out dataReady);
                Debug.Assert(result == TdsOperationStatus.Done, "Should always return Done when _syncOverAsync is set");
                return dataReady;
            }
            finally
            {
                stateObj._syncOverAsync = syncOverAsync;
            }
        }

        /// <summary>
        /// Checks whether the token type is recognized. Its handler must also validate the
        /// parser state required to process it.
        /// </summary>
        /// <param name="token">Token to check</param>
        /// <returns>True if the token is a valid TDS token, otherwise false</returns>
        internal static bool IsValidTdsToken(byte token)
        {
            return (
                token == TdsEnums.SQLERROR ||
                token == TdsEnums.SQLINFO ||
                token == TdsEnums.SQLLOGINACK ||
                token == TdsEnums.SQLENVCHANGE ||
                token == TdsEnums.SQLRETURNVALUE ||
                token == TdsEnums.SQLRETURNSTATUS ||
                token == TdsEnums.SQLCOLNAME ||
                token == TdsEnums.SQLCOLFMT ||
                token == TdsEnums.SQLRESCOLSRCS ||
                token == TdsEnums.SQLDATACLASSIFICATION ||
                token == TdsEnums.SQLCOLMETADATA ||
                token == TdsEnums.SQLALTMETADATA ||
                token == TdsEnums.SQLTABNAME ||
                token == TdsEnums.SQLCOLINFO ||
                token == TdsEnums.SQLORDER ||
                token == TdsEnums.SQLALTROW ||
                token == TdsEnums.SQLROW ||
                token == TdsEnums.SQLNBCROW ||
                token == TdsEnums.SQLDONE ||
                token == TdsEnums.SQLDONEPROC ||
                token == TdsEnums.SQLDONEINPROC ||
                token == TdsEnums.SQLROWCRC ||
                token == TdsEnums.SQLSECLEVEL ||
                token == TdsEnums.SQLPROCID ||
                token == TdsEnums.SQLOFFSET ||
                token == TdsEnums.SQLSSPI ||
                token == TdsEnums.SQLFEATUREEXTACK ||
                token == TdsEnums.SQLSESSIONSTATE ||
                token == TdsEnums.SQLFEDAUTHINFO);
        }

        /// <summary>
        /// Rejects invalid token prerequisites using the existing parsing error, after ensuring
        /// the connection cannot be reused. This does not convert other failures to SqlException.
        /// </summary>
        internal void ThrowCorruptedTdsStream()
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "<sc.TdsParser|ERR> Invalid state for received TDS token. Object ID {0}", ObjectID);
            _state = TdsParserState.Broken;
            _connHandler.BreakConnection();
            throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
        }

        // Main parse loop for the top-level tds tokens, calls back into the I*Handler interfaces
        internal TdsOperationStatus TryRun(RunBehavior runBehavior, SqlCommand cmdHandler, SqlDataReader dataStream, BulkCopySimpleResultSet bulkCopyHandler, TdsParserStateObject stateObj, out bool dataReady)
        {
            Debug.Assert((SniContext.Undefined != stateObj.SniContext) &&       // SniContext must not be Undefined
                ((stateObj._attentionSent) || ((SniContext.Snix_Execute != stateObj.SniContext) && (SniContext.Snix_SendRows != stateObj.SniContext))),  // SniContext should not be Execute or SendRows unless attention was sent (and, therefore, we are looking for an ACK)
                        $"Unexpected SniContext on call to TryRun; SniContext={stateObj.SniContext}");

            if (TdsParserState.Broken == State || TdsParserState.Closed == State)
            {
                dataReady = true;
                return TdsOperationStatus.Done; // Just in case this is called in a loop, expecting data to be returned.
            }

            TdsOperationStatus result;
            dataReady = false;

            do
            {
                // If there is data ready, but we didn't exit the loop, then something is wrong
                Debug.Assert(!dataReady, "dataReady not expected - did we forget to skip the row?");

                if (stateObj.IsTimeoutStateExpired)
                {
                    runBehavior = RunBehavior.Attention;
                }

                if (TdsParserState.Broken == State || TdsParserState.Closed == State)
                {
                    break; // jump out of the loop if the state is already broken or closed.
                }

                if (!stateObj._accumulateInfoEvents && (stateObj._pendingInfoEvents != null))
                {
                    if (RunBehavior.Clean != (RunBehavior.Clean & runBehavior))
                    {
                        SqlConnection connection = null;
                        if (_connHandler != null)
                        {
                            connection = _connHandler.Connection; // SqlInternalConnection holds the user connection object as a weak ref
                        }

                        // We are omitting checks for error.Class in the code below (see processing of INFO) since we know (and assert) that error class
                        // error.Class < TdsEnums.MIN_ERROR_CLASS for info message.
                        // Also we know that TdsEnums.MIN_ERROR_CLASS<TdsEnums.MAX_USER_CORRECTABLE_ERROR_CLASS
                        if ((connection != null) && connection.FireInfoMessageEventOnUserErrors)
                        {
                            foreach (SqlError error in stateObj._pendingInfoEvents)
                            {
                                FireInfoMessageEvent(connection, cmdHandler, stateObj, error);
                            }
                        }
                        else
                        {
                            foreach (SqlError error in stateObj._pendingInfoEvents)
                            {
                                stateObj.AddWarning(error);
                            }
                        }

                    }
                    stateObj._pendingInfoEvents = null;
                }

                byte token;
                result = stateObj.TryReadByte(out token);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (!IsValidTdsToken(token))
                {
#if DEBUG
                    string message = stateObj.DumpBuffer();
                    Debug.Fail(message);
#endif
                    _state = TdsParserState.Broken;
                    _connHandler.BreakConnection();
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Run|ERR> Potential multi-threaded misuse of connection, unexpected TDS token found {0}", ObjectID);
#if DEBUG
                    throw new InvalidOperationException(message);
#else
                    throw SQL.ParsingErrorToken(ParsingErrorState.InvalidTdsTokenReceived, token); // MDAC 82443
#endif
                }

                int tokenLength;
                result = TryGetTokenLength(token, stateObj, out tokenLength);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                switch (token)
                {
                    case TdsEnums.SQLERROR:
                    case TdsEnums.SQLINFO:
                        {
                            if (token == TdsEnums.SQLERROR)
                            {
                                stateObj.HasReceivedError = true; // Keep track of the fact error token was received - for Done processing.
                            }

                            SqlError error;
                            result = TryProcessError(token, stateObj, cmdHandler, out error);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            if (token == TdsEnums.SQLINFO && stateObj._accumulateInfoEvents)
                            {
                                Debug.Assert(error.Class < TdsEnums.MIN_ERROR_CLASS, "INFO with class > TdsEnums.MIN_ERROR_CLASS");

                                if (stateObj._pendingInfoEvents == null)
                                {
                                    stateObj._pendingInfoEvents = new List<SqlError>();
                                }

                                stateObj._pendingInfoEvents.Add(error);
                                stateObj._syncOverAsync = true;
                                break;
                            }

                            if (RunBehavior.Clean != (RunBehavior.Clean & runBehavior))
                            {
                                // If FireInfoMessageEventOnUserErrors is true, we have to fire event without waiting.
                                // Otherwise we can go ahead and add it to errors/warnings collection.
                                SqlConnection connection = null;
                                if (_connHandler != null)
                                {
                                    connection = _connHandler.Connection; // SqlInternalConnection holds the user connection object as a weak ref
                                }

                                if ((connection != null) &&
                                    (connection.FireInfoMessageEventOnUserErrors == true) &&
                                    (error.Class <= TdsEnums.MAX_USER_CORRECTABLE_ERROR_CLASS))
                                {
                                    // Fire SqlInfoMessage here
                                    FireInfoMessageEvent(connection, cmdHandler, stateObj, error);
                                }
                                else
                                {
                                    // insert error/info into the appropriate exception - warning if info, exception if error
                                    if (error.Class < TdsEnums.MIN_ERROR_CLASS)
                                    {
                                        stateObj.AddWarning(error);
                                    }
                                    else if (error.Class < TdsEnums.FATAL_ERROR_CLASS)
                                    {
                                        // VSTFDEVDIV 479643: continue results processing for all non-fatal errors (<20)

                                        stateObj.AddError(error);

                                        // Add it to collection - but do NOT change run behavior UNLESS
                                        // we are in an ExecuteReader call - at which time we will be throwing
                                        // anyways so we need to consume all errors.  This is not the case
                                        // if we have already given out a reader.  If we have already given out
                                        // a reader we need to throw the error but not halt further processing.  We used to
                                        // halt processing.

                                        if (dataStream != null)
                                        { // Webdata 104560
                                            if (!dataStream.IsInitialized)
                                            {
                                                runBehavior = RunBehavior.UntilDone;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        stateObj.AddError(error);

                                        // Else we have a fatal error and we need to change the behavior
                                        // since we want the complete error information in the exception.
                                        // Besides - no further results will be received.
                                        runBehavior = RunBehavior.UntilDone;
                                    }
                                }
                            }
                            else if (error.Class >= TdsEnums.FATAL_ERROR_CLASS)
                            {
                                stateObj.AddError(error);
                            }
                            break;
                        }

                    case TdsEnums.SQLCOLINFO:
                        {
                            if (dataStream != null)
                            {
                                TdsColumnMetadataToken metaDataSet;
                                result = TryProcessColInfo(dataStream.MetaData, dataStream, stateObj, out metaDataSet);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                result = dataStream.TrySetMetaData(metaDataSet, false);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                dataStream.BrowseModeInfoConsumed = true;
                            }
                            else
                            {
                                // no dataStream
                                result = stateObj.TrySkipBytes(tokenLength);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            break;
                        }

                    case TdsEnums.SQLDONE:
                    case TdsEnums.SQLDONEPROC:
                    case TdsEnums.SQLDONEINPROC:
                        {
                            // RunBehavior can be modified - see SQL BU DT 269516 & 290090
                            result = TryProcessDone(cmdHandler, dataStream, ref runBehavior, stateObj);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            if ((token == TdsEnums.SQLDONEPROC) && (cmdHandler != null))
                            {
                                // If the current parse/read is for the results of describe parameter encryption RPC requests,
                                // call a different handler which will update the describe parameter encryption RPC structures
                                // with the results, instead of the actual user RPC requests.
                                if (cmdHandler.IsDescribeParameterEncryptionRPCCurrentlyInProgress)
                                {
                                    cmdHandler.OnDoneDescribeParameterEncryptionProc(stateObj);
                                }
                                else
                                {
                                    cmdHandler.OnDoneProc(stateObj);
                                }
                            }

                            break;
                        }

                    case TdsEnums.SQLORDER:
                        {
                            // don't do anything with the order token so read off the pipe
                            result = stateObj.TrySkipBytes(tokenLength);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }

                    case TdsEnums.SQLENVCHANGE:
                        {
                            // ENVCHANGE must be processed synchronously (since it can modify the state of many objects)
                            stateObj._syncOverAsync = true;

                            SqlEnvChange env;
                            result = TryProcessEnvChange(tokenLength, stateObj, out env);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            while (env != null)
                            {
                                if (!Connection.IgnoreEnvChange)
                                {
                                    switch (env._type)
                                    {
                                        case TdsEnums.ENV_BEGINTRAN:
                                        case TdsEnums.ENV_ENLISTDTC:
                                            // When we get notification from the server of a new
                                            // transaction, we move any pending transaction over to
                                            // the current transaction, then we store the token in it.
                                            // if there isn't a pending transaction, then it's either
                                            // a TSQL transaction or a distributed transaction.
                                            Debug.Assert(_currentTransaction == null, "non-null current transaction with an ENV Change");
                                            _currentTransaction = _pendingTransaction;
                                            _pendingTransaction = null;

                                            if (_currentTransaction != null)
                                            {
                                                _currentTransaction.TransactionId = env._newLongValue;   // this is defined as a ULongLong in the server and in the TDS Spec.
                                            }
                                            else
                                            {
                                                TransactionType transactionType = (TdsEnums.ENV_BEGINTRAN == env._type) ? TransactionType.LocalFromTSQL : TransactionType.Distributed;
                                                _currentTransaction = new SqlInternalTransaction(_connHandler, transactionType, null, env._newLongValue);
                                            }
                                            if (_statistics != null && !_statisticsIsInTransaction)
                                            {
                                                _statistics.SafeIncrement(ref _statistics._transactions);
                                            }
                                            _statisticsIsInTransaction = true;
                                            _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                                            break;
                                        case TdsEnums.ENV_DEFECTDTC:
                                        case TdsEnums.ENV_TRANSACTIONENDED:
                                        case TdsEnums.ENV_COMMITTRAN:
                                            // SQLHOT 483
                                            //  Must clear the retain id if the server-side transaction ends by anything other
                                            //  than rollback.
                                            _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                                            goto case TdsEnums.ENV_ROLLBACKTRAN;
                                        case TdsEnums.ENV_ROLLBACKTRAN:
                                            // When we get notification of a completed transaction
                                            // we null out the current transaction.
                                            if (_currentTransaction != null)
                                            {
#if DEBUG
                                                // Check null for case where Begin and Rollback obtained in the same message.
                                                if (SqlInternalTransaction.NullTransactionId != _currentTransaction.TransactionId)
                                                {
                                                    Debug.Assert(_currentTransaction.TransactionId != env._newLongValue, "transaction id's are not equal!");
                                                }
#endif

                                                if (TdsEnums.ENV_COMMITTRAN == env._type)
                                                {
                                                    _currentTransaction.Completed(TransactionState.Committed);
                                                }
                                                else if (TdsEnums.ENV_ROLLBACKTRAN == env._type)
                                                {
                                                    //  Hold onto transaction id if distributed tran is rolled back.  This must
                                                    //  be sent to the server on subsequent executions even though the transaction
                                                    //  is considered to be rolled back.
                                                    if (_currentTransaction.IsDistributed && _currentTransaction.IsActive)
                                                    {
                                                        _retainedTransactionId = env._oldLongValue;
                                                    }
                                                    _currentTransaction.Completed(TransactionState.Aborted);
                                                }
                                                else
                                                {
                                                    // TODO: While not techically necessary at this point, we are not certain whether TransactionEnded indicates Committed, Aborted or Unknown - this is fine for now, but we should investigate.
                                                    _currentTransaction.Completed(TransactionState.Unknown);
                                                }
                                                _currentTransaction = null;
                                            }
                                            _statisticsIsInTransaction = false;
                                            break;

                                        default:
                                            _connHandler.OnEnvChange(env);
                                            break;
                                    }
                                }
                                SqlEnvChange head = env;
                                env = env._next;
                                head.Clear();
                                head = null;
                            }
                            break;
                        }
                    case TdsEnums.SQLLOGINACK:
                        {
                            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryRun|SEC> Received login acknowledgement token");
                            result = TryProcessLoginAck(stateObj);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            _connHandler.OnLoginAck();
                            break;
                        }
                    case TdsEnums.SQLFEATUREEXTACK:
                        {
                            result = TryProcessFeatureExtAck(stateObj);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }
                    case TdsEnums.SQLFEDAUTHINFO:
                        {
                            _connHandler._federatedAuthenticationInfoReceived = true;
                            SqlFedAuthInfo info;

                            result = TryProcessFedAuthInfo(stateObj, tokenLength, out info);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            _connHandler.OnFedAuthInfo(info);
                            break;
                        }
                    case TdsEnums.SQLSESSIONSTATE:
                        {
                            result = TryProcessSessionState(stateObj, tokenLength, _connHandler._currentSessionData);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }
                    case TdsEnums.SQLCOLMETADATA:
                        {
                            if (tokenLength != TdsEnums.VARNULL)
                            {
                                TdsColumnMetadataToken metadata;
                                result = TryProcessMetaData(tokenLength, stateObj, out metadata,
                                                        cmdHandler?.ColumnEncryptionSetting ?? SqlCommandColumnEncryptionSetting.UseConnectionSetting);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                stateObj._cleanupMetaData = metadata;
                            }
                            else
                            {
                                if (cmdHandler != null)
                                {
                                    stateObj._cleanupMetaData = cmdHandler.MetaData;
                                }
                            }

                            byte peekedToken;
                            result = stateObj.TryPeekByte(out peekedToken);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            if (TdsEnums.SQLDATACLASSIFICATION == peekedToken)
                            {
                                byte dataClassificationToken;
                                result = stateObj.TryReadByte(out dataClassificationToken);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                Debug.Assert(TdsEnums.SQLDATACLASSIFICATION == dataClassificationToken);

                                SensitivityClassification sensitivityClassification;
                                result = TryProcessDataClassification(stateObj, out sensitivityClassification);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                if (dataStream != null)
                                {
                                    result = dataStream.TrySetSensitivityClassification(sensitivityClassification);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        return result;
                                    }
                                }

                                // update peekedToken
                                result = stateObj.TryPeekByte(out peekedToken);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }

                            if (dataStream != null)
                            {
                                result = dataStream.TrySetMetaData(stateObj._cleanupMetaData, (TdsEnums.SQLTABNAME == peekedToken || TdsEnums.SQLCOLINFO == peekedToken));
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else if (bulkCopyHandler != null)
                            {
                                bulkCopyHandler.SetMetaData(stateObj._cleanupMetaData);
                            }
                            break;
                        }
                    case TdsEnums.SQLROW:
                    case TdsEnums.SQLNBCROW:
                        {
                            if (stateObj._cleanupMetaData == null)
                            {
                                ThrowCorruptedTdsStream();
                            }

                            if (token == TdsEnums.SQLNBCROW)
                            {
                                result = stateObj.TryStartNewRow(isNullCompressed: true, nullBitmapColumnsCount: stateObj._cleanupMetaData.Length);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else
                            {
                                result = stateObj.TryStartNewRow(isNullCompressed: false);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }

                            if (bulkCopyHandler != null)
                            {
                                // TODO: Consider improving Bulk Copy performance by avoiding boxing.
                                result = TryProcessRow(stateObj._cleanupMetaData, bulkCopyHandler.CreateRowBuffer(), bulkCopyHandler.CreateIndexMap(), stateObj);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else if (RunBehavior.ReturnImmediately != (RunBehavior.ReturnImmediately & runBehavior))
                            {
                                result = TrySkipRow(stateObj._cleanupMetaData, stateObj);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else
                            {
                                dataReady = true;
                            }

                            if (_statistics != null)
                            {
                                _statistics.WaitForDoneAfterRow = true;
                            }
                            break;
                        }
                    case TdsEnums.SQLRETURNSTATUS:
                        int status;
                        result = stateObj.TryReadInt32(out status);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (cmdHandler != null)
                        {
                            cmdHandler.OnReturnStatus(status);
                        }
                        break;
                    case TdsEnums.SQLRETURNVALUE:
                        {
                            result = TryProcessReturnValue(
                                tokenLength,
                                stateObj,
                                out TdsReturnValueToken returnValueToken,
                                cmdHandler?.ColumnEncryptionSetting ?? SqlCommandColumnEncryptionSetting.UseConnectionSetting);

                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            if (cmdHandler != null)
                            {
                                cmdHandler.OnReturnValue(returnValueToken, stateObj);
                            }
                            break;
                        }
                    case TdsEnums.SQLSSPI:
                        {
                            // token length is length of SSPI data - call ProcessSSPI with it

                            Debug.Assert(stateObj._syncOverAsync, "ProcessSSPI does not support retry, do not attempt asynchronously");
                            stateObj._syncOverAsync = true;

                            ProcessSSPI(tokenLength);
                            break;
                        }
                    case TdsEnums.SQLTABNAME:
                        {
                            if (dataStream != null)
                            {
                                TdsTableName[] tableNames;
                                result = TryProcessTableName(tokenLength, stateObj, out tableNames);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                dataStream.TableNames = tableNames;
                            }
                            else
                            {
                                result = stateObj.TrySkipBytes(tokenLength);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            break;
                        }
                    case TdsEnums.SQLRESCOLSRCS:
                        {
                            result = TryProcessResColSrcs(stateObj, tokenLength);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }

                    // deprecated
                    case TdsEnums.SQLALTMETADATA:
                        {
                            stateObj.CloneCleanupAltMetaDataSetArray();

                            if (stateObj._cleanupAltMetaDataSetArray == null)
                            {
                                // create object on demand (lazy creation)
                                stateObj._cleanupAltMetaDataSetArray = new TdsAltMetadataCollection();
                            }

                            TdsColumnMetadataToken cleanupAltMetaDataSet;
                            result = TryProcessAltMetaData(tokenLength, stateObj, out cleanupAltMetaDataSet);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            stateObj._cleanupAltMetaDataSetArray.SetAltMetadata(cleanupAltMetaDataSet);
                            if (dataStream != null)
                            {
                                byte metadataConsumedByte;
                                result = stateObj.TryPeekByte(out metadataConsumedByte);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                result = dataStream.TrySetAltMetaDataSet(cleanupAltMetaDataSet, (TdsEnums.SQLALTMETADATA != metadataConsumedByte));
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }

                            break;
                        }
                    case TdsEnums.SQLALTROW:
                        {
                            if (stateObj._cleanupAltMetaDataSetArray == null)
                            {
                                ThrowCorruptedTdsStream();
                            }

                            result = stateObj.TryStartNewRow(isNullCompressed: false);
                            if (result != TdsOperationStatus.Done)
                            {
                                // altrows are not currently null compressed
                                return result;
                            }

                            // read will call run until dataReady. Must not read any data if return immediately set
                            if (RunBehavior.ReturnImmediately != (RunBehavior.ReturnImmediately & runBehavior))
                            {
                                ushort altRowId;
                                result = stateObj.TryReadUInt16(out altRowId);
                                if (result != TdsOperationStatus.Done)
                                {
                                    // get altRowId
                                    return result;
                                }

                                TdsColumnMetadataToken metadata =
                                    stateObj._cleanupAltMetaDataSetArray.GetAltMetadata(altRowId);
                                if (metadata == null)
                                {
                                    ThrowCorruptedTdsStream();
                                }

                                result = TrySkipRow(metadata, stateObj);
                                if (result != TdsOperationStatus.Done)
                                {
                                    // skip altRow
                                    return result;
                                }
                            }
                            else
                            {
                                dataReady = true;
                            }

                            break;
                        }

                    default:
                        Debug.Fail("Unhandled token:  " + token.ToString(CultureInfo.InvariantCulture));
                        break;
                }

                Debug.Assert(stateObj.HasPendingData || !dataReady, "dataReady is set, but there is no pending data");
            }

            // Loop while data pending & runbehavior not return immediately, OR
            // if in attention case, loop while no more pending data & attention has not yet been
            // received.
            while ((stateObj.HasPendingData &&
                    (RunBehavior.ReturnImmediately != (RunBehavior.ReturnImmediately & runBehavior))) ||
                (!stateObj.HasPendingData && stateObj._attentionSent && !stateObj.HasReceivedAttention));

#if DEBUG
            if ((stateObj.HasPendingData) && (!dataReady))
            {
                byte token;
                result = stateObj.TryPeekByte(out token);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                Debug.Assert(IsValidTdsToken(token), $"DataReady is false, but next token is not valid: {token,-2:X2}");
            }
#endif

            if (!stateObj.HasPendingData)
            {
                if (CurrentTransaction != null)
                {
                    CurrentTransaction.Activate();
                }
            }

            // if we received an attention (but this thread didn't send it) then
            // we throw an Operation Cancelled error
            if (stateObj.HasReceivedAttention)
            {
                // Dev11 #344723: SqlClient stress test suspends System_Data!Tcp::ReadSync via a call to SqlDataReader::Close
                // Spin until SendAttention has cleared _attentionSending, this prevents a race condition between receiving the attention ACK and setting _attentionSent
                TryRunSetupSpinWaitContinuation(stateObj);

                Debug.Assert(stateObj._attentionSent, "Attention ACK has been received without attention sent");
                if (stateObj._attentionSent)
                {
                    // Reset attention state.
                    stateObj._attentionSent = false;
                    stateObj.HasReceivedAttention = false;

                    if (RunBehavior.Clean != (RunBehavior.Clean & runBehavior) && !stateObj.IsTimeoutStateExpired)
                    {
                        // Add attention error to collection - if not RunBehavior.Clean!
                        stateObj.AddError(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, _server, SQLMessage.OperationCancelled(), "", 0, exception: null, batchIndex: cmdHandler?.GetCurrentBatchIndex() ?? -1));
                    }
                }
            }

            if (stateObj.HasErrorOrWarning)
            {
                ThrowExceptionAndWarning(stateObj, cmdHandler);
            }
            return TdsOperationStatus.Done;
        }

        // This is in its own method to avoid always allocating the lambda in TryRun
        private static void TryRunSetupSpinWaitContinuation(TdsParserStateObject stateObj) => SpinWait.SpinUntil(() => !stateObj._attentionSending);

        private TdsOperationStatus TryProcessEnvChange(int tokenLength, TdsParserStateObject stateObj, out SqlEnvChange sqlEnvChange)
        {
            // There could be multiple environment change messages following this token.
            byte byteLength;
            int processedLength = 0;
            SqlEnvChange head = null;
            SqlEnvChange tail = null;

            sqlEnvChange = null;

            while (tokenLength > processedLength)
            {
                SqlEnvChange env = new SqlEnvChange();
                TdsOperationStatus result = stateObj.TryReadByte(out env._type);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (head is null)
                {
                    head = env;
                    tail = env;
                }
                else
                {
                    tail._next = env;
                    tail = env;
                }

                switch (env._type)
                {
                    case TdsEnums.ENV_DATABASE:
                    case TdsEnums.ENV_LANG:
                        result = TryReadTwoStringFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    // TdsEnums.ENV_CHARSET (3) is only supported in TDS <= 7 which is no longer supported

                    case TdsEnums.ENV_PACKETSIZE:
                        // take care of packet size right here
                        Debug.Assert(stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                        if (TryReadTwoStringFields(env, stateObj) != TdsOperationStatus.Done)
                        {
                            // Changing packet size does not support retry, should not pend"
                            throw SQL.SynchronousCallMayNotPend();
                        }

                        // Only set on physical state object - this should only occur on LoginAck prior
                        // to MARS initialization!
                        int packetSize = int.Parse(env._newValue, NumberStyles.Integer, CultureInfo.InvariantCulture);

                        SqlClientEventSource.Log.TryTraceEvent("{0}.{1} | Info | Server sent env packet size change of {2}, ClientConnectionID {3}",
                            nameof(TdsParser), nameof(TryProcessEnvChange), packetSize, _connHandler._clientConnectionId);

                        if (_physicalStateObj.SetPacketSize(packetSize))
                        {
                            // If packet size changed, we need to release our SNIPackets since
                            // those are tied to packet size of connection.
                            _physicalStateObj.ClearAllWritePackets();

                            // Update SNI ConsumerInfo value to be resulting packet size
                            uint unsignedPacketSize = (uint)packetSize;
                            uint bufferSizeResult = _physicalStateObj.SetConnectionBufferSize(ref unsignedPacketSize);

                            Debug.Assert(bufferSizeResult == TdsEnums.SNI_SUCCESS, "Unexpected failure state upon calling SNISetInfo");
                        }

                        break;

                    // TdsEnums.ENV_LOCALE (5) is only supported in TDS <= 7 which is no longer supported

                    // TdsEnums.ENV_COMPFLAGS (6) is only supported in TDS <= 7 which is no longer supported

                    case TdsEnums.ENV_COLLATION:
                        Debug.Assert(env._newLength == 5 || env._newLength == 0, "Improper length in new collation!");
                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newLength = byteLength;
                        if (env._newLength == 5)
                        {
                            result = TryProcessCollation(stateObj, out env._newCollation);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            // Give the parser the new collation values in case parameters don't specify one
                            _defaultCollation = env._newCollation;

                            // UTF8 collation
                            if (env._newCollation.IsUTF8)
                            {
                                _defaultEncoding = s_utf8EncodingWithoutBom;
                            }
                            else
                            {
                                int newCodePage = GetCodePage(env._newCollation, stateObj);
                                if (newCodePage != _defaultCodePage)
                                {
                                    _defaultCodePage = newCodePage;
                                    _defaultEncoding = System.Text.Encoding.GetEncoding(_defaultCodePage);
                                }
                            }
                            _defaultLCID = env._newCollation.LCID;
                        }

                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._oldLength = byteLength;
                        Debug.Assert(env._oldLength == 5 || env._oldLength == 0, "Improper length in old collation!");
                        if (env._oldLength == 5)
                        {
                            // The old collation is not used; read it to advance past it.
                            result = TryProcessCollation(stateObj, out _);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        env._length = 3 + env._newLength + env._oldLength;
                        break;

                    case TdsEnums.ENV_BEGINTRAN:
                    case TdsEnums.ENV_COMMITTRAN:
                    case TdsEnums.ENV_ROLLBACKTRAN:
                    case TdsEnums.ENV_ENLISTDTC:
                    case TdsEnums.ENV_DEFECTDTC:
                    case TdsEnums.ENV_TRANSACTIONENDED:
                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newLength = byteLength;
                        Debug.Assert(env._newLength == 0 || env._newLength == 8, "Improper length for new transaction id!");

                        if (env._newLength > 0)
                        {
                            result = stateObj.TryReadInt64(out env._newLongValue);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            Debug.Assert(env._newLongValue != SqlInternalTransaction.NullTransactionId, "New transaction id is null?"); // the server guarantees that zero is an invalid transaction id.
                        }
                        else
                        {
                            env._newLongValue = SqlInternalTransaction.NullTransactionId; // the server guarantees that zero is an invalid transaction id.
                        }

                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._oldLength = byteLength;
                        Debug.Assert(env._oldLength == 0 || env._oldLength == 8, "Improper length for old transaction id!");

                        if (env._oldLength > 0)
                        {
                            result = stateObj.TryReadInt64(out env._oldLongValue);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            Debug.Assert(env._oldLongValue != SqlInternalTransaction.NullTransactionId, "Old transaction id is null?"); // the server guarantees that zero is an invalid transaction id.
                        }
                        else
                        {
                            env._oldLongValue = SqlInternalTransaction.NullTransactionId; // the server guarantees that zero is an invalid transaction id.
                        }

                        // env.length includes 1 byte type token
                        env._length = 3 + env._newLength + env._oldLength;
                        break;

                    case TdsEnums.ENV_LOGSHIPNODE:
                        // env.newBinValue is secondary node, env.oldBinValue is witness node
                        // comes before LoginAck so we can't assert this
                        result = TryReadTwoStringFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    case TdsEnums.ENV_PROMOTETRANSACTION:
                        result = stateObj.TryReadInt32(out env._newLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            // new value has 4 byte length
                            return result;
                        }
                        if (env._newLength < 0 || env._newLength > TdsEnums.MaxPromoteTransactionLength)
                        {
                            throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, env._newLength);
                        }
                        // read new value with 4 byte length
                        env._newBinValue = new byte[env._newLength];
                        result = stateObj.TryReadByteArray(env._newBinValue, env._newLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._oldLength = byteLength;
                        Debug.Assert(0 == env._oldLength, "old length should be zero");

                        // env.length includes 1 byte for type token
                        env._length = 5 + env._newLength;
                        break;

                    case TdsEnums.ENV_TRANSACTIONMANAGERADDRESS:
                    case TdsEnums.ENV_SPRESETCONNECTIONACK:
                        result = TryReadTwoBinaryFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    case TdsEnums.ENV_USERINSTANCE:
                        result = TryReadTwoStringFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    case TdsEnums.ENV_ROUTING:
                    {
                        ushort newLength;
                        result = stateObj.TryReadUInt16(out newLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newLength = newLength;
                        byte protocol;
                        result = stateObj.TryReadByte(out protocol);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        ushort port;
                        result = stateObj.TryReadUInt16(out port);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        ushort serverLen;
                        result = stateObj.TryReadUInt16(out serverLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        string serverName;
                        result = stateObj.TryReadString(serverLen, out serverName);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newRoutingInfo = new TdsEnvChangeRoutingInfo(protocol, port, serverName);
                        ushort oldLength;
                        result = stateObj.TryReadUInt16(out oldLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        result = stateObj.TrySkipBytes(oldLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        // Set the total length of the token
                        // total = headers + size of new value + size of old value
                        // headers = token id+newLengthHeader+oldLengthHeader = sizeof(byte) + 2*sizeof(UInt16) = 5
                        env._length = env._newLength + oldLength + 5;
                        break;
                    }

                    case TdsEnums.ENV_ENHANCEDROUTING:
                    {
                        result = TryProcessEnhancedRoutingToken(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }

                    default:
                        Debug.Fail("Unknown environment change token: " + env._type);
                        break;
                }
                processedLength += env._length;
            }

            sqlEnvChange = head;
            return TdsOperationStatus.Done;
        }

        /// <summary>
        /// Processes an enhanced routing ENVCHANGE token from the TDS stream.
        /// This token contains the routing information for the connection, including the protocol,
        /// port, server name, and database name. The enhanced routing token has the following structure:
        /// <list type="bullet">
        ///     <item>NewValueLength (USHORT) - length of the new value</item>
        ///     <item>Protocol (BYTE) - routing protocol (must be 0 = TCP)</item>
        ///     <item>Port (USHORT) - routing port number</item>
        ///     <item>AlternateServerNameLength (USHORT) - length of the alternate server name in characters</item>
        ///     <item>AlternateServerName (UNICODE_STRING) - the server name to route to</item>
        ///     <item>AlternateDatabaseNameLength (USHORT) - length of the alternate database name in characters</item>
        ///     <item>AlternateDatabaseName (UNICODE_STRING) - the database name to route to</item>
        ///     <item>OldValueLength (USHORT) - length of the old value</item>
        ///     <item>OldValue (BYTE[]) - old value (skipped)</item>
        /// </list>
        /// </summary>
        private TdsOperationStatus TryProcessEnhancedRoutingToken(SqlEnvChange env, TdsParserStateObject stateObj)
        {
            ushort newLength;
            TdsOperationStatus result = stateObj.TryReadUInt16(out newLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            env._newLength = newLength;

            byte protocol;
            result = stateObj.TryReadByte(out protocol);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort port;
            result = stateObj.TryReadUInt16(out port);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort serverLen;
            result = stateObj.TryReadUInt16(out serverLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string serverName;
            result = stateObj.TryReadString(serverLen, out serverName);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort databaseLen;
            result = stateObj.TryReadUInt16(out databaseLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string databaseName;
            result = stateObj.TryReadString(databaseLen, out databaseName);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            env._newRoutingInfo = new TdsEnvChangeRoutingInfo(protocol, port, serverName, databaseName);

            ushort oldLength;
            result = stateObj.TryReadUInt16(out oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TrySkipBytes(oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // 5 = 2*sizeof(UInt16)+sizeof(byte) [token+newLength+oldLength]
            env._length = env._newLength + oldLength + 5;

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadTwoBinaryFields(SqlEnvChange env, TdsParserStateObject stateObj)
        {
            // Used by ProcessEnvChangeToken
            byte byteLength;
            TdsOperationStatus result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            env._newLength = byteLength;
            env._newBinValue = ArrayPool<byte>.Shared.Rent(env._newLength);
            env._newBinRented = true;
            result = stateObj.TryReadByteArray(env._newBinValue, env._newLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            env._oldLength = byteLength;
            env._oldBinValue = ArrayPool<byte>.Shared.Rent(env._oldLength);
            env._oldBinRented = true;
            result = stateObj.TryReadByteArray(env._oldBinValue, env._oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // env.length includes 1 byte type token
            env._length = 3 + env._newLength + env._oldLength;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadTwoStringFields(SqlEnvChange env, TdsParserStateObject stateObj)
        {
            // Used by ProcessEnvChangeToken
            byte newLength, oldLength;
            string newValue;
            TdsOperationStatus result = stateObj.TryReadByte(out newLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadString(newLength, out newValue);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            // The old value is not used; read it to advance past it.
            result = stateObj.TryReadString(oldLength, out _);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            env._newLength = newLength;
            env._newValue = newValue;
            env._oldLength = oldLength;

            // env.length includes 1 byte type token
            env._length = 3 + env._newLength * 2 + env._oldLength * 2;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessDone(SqlCommand cmd, SqlDataReader reader, ref RunBehavior run, TdsParserStateObject stateObj)
        {
            ushort curCmd;
            ushort status;
            int count;

            if (LocalAppContextSwitches.MakeReadAsyncBlocking)
            {
                // Don't retry TryProcessDone
                stateObj._syncOverAsync = true;
            }

            // status
            // command
            // rowcount (valid only if DONE_COUNT bit is set)

            TdsOperationStatus result = stateObj.TryReadUInt16(out status);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadUInt16(out curCmd);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            long longCount;
            result = stateObj.TryReadInt64(out longCount);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            count = (int)longCount;

            // We get a done token with the attention bit set
            if (TdsEnums.DONE_ATTN == (status & TdsEnums.DONE_ATTN))
            {
                Debug.Assert(TdsEnums.DONE_MORE != (status & TdsEnums.DONE_MORE), "Not expecting DONE_MORE when receiving DONE_ATTN");
                Debug.Assert(stateObj._attentionSent, "Received attention done without sending one!");
                stateObj.HasReceivedAttention = true;
                Debug.Assert(stateObj._inBytesUsed == stateObj._inBytesRead && stateObj._inBytesPacket == 0, "DONE_ATTN received with more data left on wire");
            }
            if (cmd != null && (TdsEnums.DONE_COUNT == (status & TdsEnums.DONE_COUNT)))
            {
                if (curCmd != TdsEnums.SELECT)
                {
                    if (cmd.IsDescribeParameterEncryptionRPCCurrentlyInProgress)
                    {
                        // The below line is used only for debug asserts and not exposed publicly or impacts functionality otherwise.
                        cmd.RowsAffectedByDescribeParameterEncryption = count;
                    }
                    else
                    {
                        cmd.InternalRecordsAffected = count;
                    }
                }
                // Skip the bogus DONE counts sent by the server
                if (stateObj.HasReceivedColumnMetadata || (curCmd != TdsEnums.SELECT))
                {
                    cmd.OnStatementCompleted(count);
                }
            }

            stateObj.HasReceivedColumnMetadata = false;

            // Surface exception for DONE_ERROR in the case we did not receive an error token
            // in the stream, but an error occurred.  In these cases, we throw a general server error.  The
            // situations where this can occur are: an invalid buffer received from client, login error
            // and the server refused our connection, and the case where we are trying to log in but
            // the server has reached its max connection limit.  Bottom line, we need to throw general
            // error in the cases where we did not receive an error token along with the DONE_ERROR.
            if ((TdsEnums.DONE_ERROR == (TdsEnums.DONE_ERROR & status)) && stateObj.ErrorCount == 0 &&
                  stateObj.HasReceivedError == false && (RunBehavior.Clean != (RunBehavior.Clean & run)))
            {
                stateObj.AddError(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, _server, SQLMessage.SevereError(), "", 0, exception: null, batchIndex: cmd?.GetCurrentBatchIndex() ?? -1));

                if (reader != null)
                { // SQL BU DT 269516
                    if (!reader.IsInitialized)
                    {
                        run = RunBehavior.UntilDone;
                    }
                }
            }

            // Similar to above, only with a more severe error.  In this case, if we received
            // the done_srverror, this exception will be added to the collection regardless.
            // MDAC #93896.  Also, per Ashwin, the server will always break the connection in this case.
            if ((TdsEnums.DONE_SRVERROR == (TdsEnums.DONE_SRVERROR & status)) && (RunBehavior.Clean != (RunBehavior.Clean & run)))
            {
                stateObj.AddError(new SqlError(0, 0, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.SevereError(), "", 0, exception: null, batchIndex: cmd?.GetCurrentBatchIndex() ?? -1));

                if (reader != null)
                { // SQL BU DT 269516
                    if (!reader.IsInitialized)
                    {
                        run = RunBehavior.UntilDone;
                    }
                }
            }

            ProcessSqlStatistics(curCmd, status, count);

            // stop if the DONE_MORE bit isn't set (see above for attention handling)
            if (TdsEnums.DONE_MORE != (status & TdsEnums.DONE_MORE))
            {
                stateObj.HasReceivedError = false;
                if (stateObj._inBytesUsed >= stateObj._inBytesRead)
                {
                    stateObj.HasPendingData = false;
                }
            }

            // _pendingData set by e.g. 'TdsExecuteSQLBatch'
            // _hasOpenResult always set to true by 'WriteMarsHeader'
            //
            if (!stateObj.HasPendingData && stateObj.HasOpenResult)
            {
                /*
                                Debug.Assert(!((sqlTransaction != null               && _distributedTransaction != null) ||
                                               (_userStartedLocalTransaction != null && _distributedTransaction != null))
                                              , "ProcessDone - have both distributed and local transactions not null!");
                */
                // WebData 112722

                stateObj.DecrementOpenResultCount();
            }

            return TdsOperationStatus.Done;
        }

        private void ProcessSqlStatistics(ushort curCmd, ushort status, int count)
        {
            // SqlStatistics bookkeeping stuff
            //
            if (_statistics != null)
            {
                // any done after row(s) counts as a resultset
                if (_statistics.WaitForDoneAfterRow)
                {
                    _statistics.SafeIncrement(ref _statistics._sumResultSets);
                    _statistics.WaitForDoneAfterRow = false;
                }

                // clear row count DONE_COUNT flag is not set
                if (!(TdsEnums.DONE_COUNT == (status & TdsEnums.DONE_COUNT)))
                {
                    count = 0;
                }

                switch (curCmd)
                {
                    case TdsEnums.INSERT:
                    case TdsEnums.DELETE:
                    case TdsEnums.UPDATE:
                    case TdsEnums.MERGE:
                        _statistics.SafeIncrement(ref _statistics._iduCount);
                        _statistics.SafeAdd(ref _statistics._iduRows, count);
                        if (!_statisticsIsInTransaction)
                        {
                            _statistics.SafeIncrement(ref _statistics._transactions);
                        }

                        break;

                    case TdsEnums.SELECT:
                        _statistics.SafeIncrement(ref _statistics._selectCount);
                        _statistics.SafeAdd(ref _statistics._selectRows, count);
                        break;

                    case TdsEnums.BEGINXACT:
                        if (!_statisticsIsInTransaction)
                        {
                            _statistics.SafeIncrement(ref _statistics._transactions);
                        }
                        _statisticsIsInTransaction = true;
                        break;

                    case TdsEnums.OPENCURSOR:
                        _statistics.SafeIncrement(ref _statistics._cursorOpens);
                        break;

                    case TdsEnums.ABORT:
                        _statisticsIsInTransaction = false;
                        break;

                    case TdsEnums.ENDXACT:
                        _statisticsIsInTransaction = false;
                        break;
                } // switch
            }
            else
            {
                switch (curCmd)
                {
                    case TdsEnums.BEGINXACT:
                        _statisticsIsInTransaction = true;
                        break;

                    case TdsEnums.ABORT:
                    case TdsEnums.ENDXACT:
                        _statisticsIsInTransaction = false;
                        break;
                }
            }
        }

        private TdsOperationStatus TryProcessFeatureExtAck(TdsParserStateObject stateObj)
        {
            // read feature ID
            byte featureId;
            do
            {
                TdsOperationStatus result = stateObj.TryReadByte(out featureId);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                if (featureId != TdsEnums.FEATUREEXT_TERMINATOR)
                {
                    uint dataLen;
                    result = stateObj.TryReadUInt32(out dataLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    if (dataLen > (uint)TdsEnums.MaxTokenDataLength)
                    {
                        throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, dataLen);
                    }
                    int dataLength = (int)dataLen;
                    byte[] data = new byte[dataLength];
                    if (dataLength > 0)
                    {
                        result = stateObj.TryReadByteArray(data, dataLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                    _connHandler.OnFeatureExtAck(featureId, data);
                }
            } while (featureId != TdsEnums.FEATUREEXT_TERMINATOR);

            // Write to DNS Cache or clean up DNS Cache for TCP protocol
            bool ret = false;
            if (_connHandler._cleanSQLDNSCaching)
            {
                ret = SQLFallbackDNSCache.Instance.DeleteDNSInfo(FQDNforDNSCache);
            }

            if (Capabilities.DnsCaching && _connHandler.pendingSQLDNSObject != null
                    && !SQLFallbackDNSCache.Instance.IsDuplicate(_connHandler.pendingSQLDNSObject))
            {
                ret = SQLFallbackDNSCache.Instance.AddDNSInfo(_connHandler.pendingSQLDNSObject);
                _connHandler.pendingSQLDNSObject = null;
            }

            // Check if column encryption was on and feature wasn't acknowledged and we aren't going to be routed to another server.
            if (Connection.RoutingInfo == null
                && _connHandler.ConnectionOptions.ColumnEncryptionSetting == SqlConnectionColumnEncryptionSetting.Enabled
                && !IsColumnEncryptionSupported)
            {
                throw SQL.TceNotSupported();
            }

            // Check if server does not support Enclave Computations and we aren't going to be routed to another server.
            if (Connection.RoutingInfo == null)
            {
                SqlConnectionAttestationProtocol attestationProtocol = _connHandler.ConnectionOptions.AttestationProtocol;

                if (TceVersionSupported < TdsEnums.MIN_TCE_VERSION_WITH_ENCLAVE_SUPPORT)
                {
                    // Check if enclave attestation url was specified and server does not support enclave computations and we aren't going to be routed to another server.
                    if (!string.IsNullOrWhiteSpace(_connHandler.ConnectionOptions.EnclaveAttestationUrl) && attestationProtocol != SqlConnectionAttestationProtocol.NotSpecified)
                    {
                        throw SQL.EnclaveComputationsNotSupported();
                    }
                    else if (!string.IsNullOrWhiteSpace(_connHandler.ConnectionOptions.EnclaveAttestationUrl))
                    {
                        throw SQL.AttestationURLNotSupported();
                    }
                    else if (_connHandler.ConnectionOptions.AttestationProtocol != SqlConnectionAttestationProtocol.NotSpecified)
                    {
                        throw SQL.AttestationProtocolNotSupported();
                    }
                }

                // Check if enclave attestation url was specified and server does not return an enclave type and we aren't going to be routed to another server.
                if (!string.IsNullOrWhiteSpace(_connHandler.ConnectionOptions.EnclaveAttestationUrl) || attestationProtocol == SqlConnectionAttestationProtocol.None)
                {
                    if (string.IsNullOrWhiteSpace(EnclaveType))
                    {
                        throw SQL.EnclaveTypeNotReturned();
                    }
                    else
                    {
                        // Check if the attestation protocol is specified and supports the enclave type.
                        if (attestationProtocol != SqlConnectionAttestationProtocol.NotSpecified && !IsValidAttestationProtocol(attestationProtocol, EnclaveType))
                        {
                            throw SQL.AttestationProtocolNotSupportEnclaveType(attestationProtocol.ToString(), EnclaveType);
                        }
                    }
                }
            }

            return TdsOperationStatus.Done;
        }

        private bool IsValidAttestationProtocol(SqlConnectionAttestationProtocol attestationProtocol, string enclaveType)
        {
            switch (enclaveType.ToUpper())
            {
                case TdsEnums.ENCLAVE_TYPE_VBS:
                    if (attestationProtocol != SqlConnectionAttestationProtocol.AAS
                        && attestationProtocol != SqlConnectionAttestationProtocol.HGS
                        && attestationProtocol != SqlConnectionAttestationProtocol.None)
                    {
                        return false;
                    }
                    break;

                case TdsEnums.ENCLAVE_TYPE_SGX:
#if ENCLAVE_SIMULATOR
                    if (attestationProtocol != SqlConnectionAttestationProtocol.AAS
                        && attestationProtocol != SqlConnectionAttestationProtocol.None)
#else
                    if (attestationProtocol != SqlConnectionAttestationProtocol.AAS)
#endif
                    {
                        return false;
                    }
                    break;

#if ENCLAVE_SIMULATOR
                case TdsEnums.ENCLAVE_TYPE_SIMULATOR:
                    if (attestationProtocol != SqlConnectionAttestationProtocol.None)
                    {
                        return false;
                    }
                    break;
#endif
                default:
                    // if we reach here, the enclave type is not supported
                    throw SQL.EnclaveTypeNotSupported(enclaveType);
            }

            return true;
        }

        private TdsOperationStatus TryReadByteString(TdsParserStateObject stateObj, out string value)
        {
            value = string.Empty;

            byte byteLen;
            TdsOperationStatus result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TryReadString(byteLen, out value);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadSensitivityLabel(TdsParserStateObject stateObj, out string label, out string id)
        {
            label = string.Empty;
            id = string.Empty;

            TdsOperationStatus result = TryReadByteString(stateObj, out label);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = TryReadByteString(stateObj, out id);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadSensitivityInformationType(TdsParserStateObject stateObj, out string informationType, out string id)
        {
            informationType = string.Empty;
            id = string.Empty;

            TdsOperationStatus result = TryReadByteString(stateObj, out informationType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = TryReadByteString(stateObj, out id);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessDataClassification(TdsParserStateObject stateObj, out SensitivityClassification sensitivityClassification)
        {
            if (DataClassificationVersion == 0)
            {
                throw SQL.ParsingError(ParsingErrorState.DataClassificationNotExpected);
            }

            sensitivityClassification = null;

            // get the labels
            TdsOperationStatus result = stateObj.TryReadUInt16(out ushort numLabels);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            List<Label> labels = new List<Label>(numLabels);
            for (ushort i = 0; i < numLabels; i++)
            {
                result = TryReadSensitivityLabel(stateObj, out string label, out string id);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                labels.Add(new Label(label, id));
            }

            // get the information types
            result = stateObj.TryReadUInt16(out ushort numInformationTypes);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            List<InformationType> informationTypes = new List<InformationType>(numInformationTypes);
            for (ushort i = 0; i < numInformationTypes; i++)
            {
                result = TryReadSensitivityInformationType(stateObj, out string informationType, out string id);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                informationTypes.Add(new InformationType(informationType, id));
            }

            // get sensitivity rank
            int sensitivityRank = (int)SensitivityRank.NOT_DEFINED;
            if (DataClassificationVersion > TdsEnums.DATA_CLASSIFICATION_VERSION_WITHOUT_RANK_SUPPORT)
            {
                result = stateObj.TryReadInt32(out sensitivityRank);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                if (!Enum.IsDefined(typeof(SensitivityRank), sensitivityRank))
                {
                    return TdsOperationStatus.InvalidData;
                }
            }

            // get the per column classification data (corresponds to order of output columns for query)
            result = stateObj.TryReadUInt16(out ushort numResultColumns);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            List<ColumnSensitivity> columnSensitivities = new List<ColumnSensitivity>(numResultColumns);
            for (ushort columnNum = 0; columnNum < numResultColumns; columnNum++)
            {
                // get sensitivity properties for all the different sources which were used in generating the column output
                result = stateObj.TryReadUInt16(out ushort numSources);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                List<SensitivityProperty> sensitivityProperties = new List<SensitivityProperty>(numSources);
                for (ushort sourceNum = 0; sourceNum < numSources; sourceNum++)
                {
                    // get the label index and then lookup label to use for source
                    result = stateObj.TryReadUInt16(out ushort labelIndex);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    Label label = null;
                    if (labelIndex != ushort.MaxValue)
                    {
                        if (labelIndex >= labels.Count)
                        {
                            throw SQL.ParsingError(ParsingErrorState.DataClassificationInvalidLabelIndex);
                        }
                        label = labels[labelIndex];
                    }

                    // get the information type index and then lookup information type to use for source
                    result = stateObj.TryReadUInt16(out ushort informationTypeIndex);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    InformationType informationType = null;
                    if (informationTypeIndex != ushort.MaxValue)
                    {
                        if (informationTypeIndex >= informationTypes.Count)
                        {
                            throw SQL.ParsingError(ParsingErrorState.DataClassificationInvalidInformationTypeIndex);
                        }
                        informationType = informationTypes[informationTypeIndex];
                    }

                    // get sensitivity rank
                    int sensitivityRankProperty = (int)SensitivityRank.NOT_DEFINED;
                    if (DataClassificationVersion > TdsEnums.DATA_CLASSIFICATION_VERSION_WITHOUT_RANK_SUPPORT)
                    {
                        result = stateObj.TryReadInt32(out sensitivityRankProperty);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (!Enum.IsDefined(typeof(SensitivityRank), sensitivityRankProperty))
                        {
                            return TdsOperationStatus.InvalidData;
                        }
                    }

                    // add sensitivity properties for the source
                    sensitivityProperties.Add(new SensitivityProperty(label, informationType, (SensitivityRank)sensitivityRankProperty));
                }
                columnSensitivities.Add(new ColumnSensitivity(sensitivityProperties));
            }

            sensitivityClassification = new SensitivityClassification(labels, informationTypes, columnSensitivities, (SensitivityRank)sensitivityRank);
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessResColSrcs(TdsParserStateObject stateObj, int tokenLength)
        {
            return stateObj.TrySkipBytes(tokenLength);
        }

        private TdsOperationStatus TryProcessSessionState(TdsParserStateObject stateObj, int length, SessionData sdata)
        {
            if (length < 5)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.SessionStateLengthTooShort, length);
            }
            if (length > TdsEnums.MaxTokenDataLength)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
            }
            uint seqNum;
            TdsOperationStatus result = stateObj.TryReadUInt32(out seqNum);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (seqNum == uint.MaxValue)
            {
                _connHandler.DoNotPoolThisConnection();
            }
            byte status;
            result = stateObj.TryReadByte(out status);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (status > 1)
            {
                throw SQL.ParsingErrorStatus(ParsingErrorState.SessionStateInvalidStatus, status);
            }
            bool recoverable = status != 0;
            length -= 5;
            while (length > 0)
            {
                byte stateId;
                result = stateObj.TryReadByte(out stateId);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                int stateLen;
                byte stateLenByte;
                result = stateObj.TryReadByte(out stateLenByte);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                if (stateLenByte < 0xFF)
                {
                    stateLen = stateLenByte;
                }
                else
                {
                    result = stateObj.TryReadInt32(out stateLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
                if (stateLen < 0 || stateLen > TdsEnums.MaxTokenDataLength)
                {
                    throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, stateLen);
                }
                byte[] buffer = null;
                lock (sdata._delta)
                {
                    if (sdata._delta[stateId] == null)
                    {
                        buffer = new byte[stateLen];
                        sdata._delta[stateId] = new SessionStateRecord { _version = seqNum, _dataLength = stateLen, _data = buffer, _recoverable = recoverable };
                        sdata._deltaDirty = true;
                        if (!recoverable)
                        {
                            checked
                            {
                                sdata._unrecoverableStatesCount++;
                            }
                        }
                    }
                    else
                    {
                        if (sdata._delta[stateId]._version <= seqNum)
                        {
                            SessionStateRecord sv = sdata._delta[stateId];
                            sv._version = seqNum;
                            sv._dataLength = stateLen;
                            if (sv._recoverable != recoverable)
                            {
                                if (recoverable)
                                {
                                    Debug.Assert(sdata._unrecoverableStatesCount > 0, "Unrecoverable states count >0");
                                    sdata._unrecoverableStatesCount--;
                                }
                                else
                                {
                                    checked
                                    {
                                        sdata._unrecoverableStatesCount++;
                                    }
                                }
                                sv._recoverable = recoverable;
                            }
                            buffer = sv._data;
                            if (buffer.Length < stateLen)
                            {
                                buffer = new byte[stateLen];
                                sv._data = buffer;
                            }
                        }
                    }
                }

                if (buffer != null)
                {
                    result = stateObj.TryReadByteArray(buffer, stateLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
                else
                {
                    result = stateObj.TrySkipBytes(stateLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                if (stateLenByte < 0xFF)
                {
                    length -= 2 + stateLen;
                }
                else
                {
                    length -= 6 + stateLen;
                }
            }
            sdata.AssertUnrecoverableStateCountIsCorrect();

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessLoginAck(TdsParserStateObject stateObj)
        {
            // read past interface type and version
            TdsOperationStatus result = stateObj.TrySkipBytes(1);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            Span<byte> b = stackalloc byte[TdsEnums.VERSION_SIZE];
            result = stateObj.TryReadByteArray(b, b.Length);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            // When connecting to SQL Server 2000, the TDS version sent
            // by the client would be a completely different value to the
            // TDS version received by the server.
            // From SQL Server 2000 SP1, the TDS version is identical. As
            // an artifact of this historical difference, the client sends
            // its TDS version to the server in a little-endian layout, and
            // receives the server's TDS version in a big-endian layout.
            // Reference: MS-TDS, 2.2.7.14, footnote on TDSVersion field.
            uint tdsVersion = BinaryPrimitives.ReadUInt32BigEndian(b);

            ADP.ValidateTdsVersion(tdsVersion);

            stateObj._outBytesUsed = stateObj._outputHeaderLen;
            byte len;
            result = stateObj.TryReadByte(out len);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TrySkipBytes(len * ADP.CharSize);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte majorVersion);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte minorVersion);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte buildNumHi);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte buildNumLo);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort buildNumber = (ushort)((buildNumHi << 8) | buildNumLo);

            Capabilities.ServerMajorVersion = majorVersion;
            Capabilities.ServerMinorVersion = minorVersion;
            Capabilities.ServerBuildNumber = buildNumber;
            Capabilities.TdsVersion = tdsVersion;

            Debug.Assert(_state == TdsParserState.OpenNotLoggedIn, "ProcessLoginAck called with state not TdsParserState.OpenNotLoggedIn");
            _state = TdsParserState.OpenLoggedIn;

            {
                if (_fMARS)
                {
                    _resetConnectionEvent = new AutoResetEvent(true);
                }
            }

            // Fail if SSE UserInstance and we have not received this info.
            if (_connHandler.ConnectionOptions.UserInstance &&
                string.IsNullOrEmpty(_connHandler.InstanceName))
            {
                stateObj.AddError(new SqlError(0, 0, TdsEnums.FATAL_ERROR_CLASS, Server, SQLMessage.UserInstanceFailure(), "", 0));
                ThrowExceptionAndWarning(stateObj);
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessFedAuthInfo(TdsParserStateObject stateObj, int tokenLen, out SqlFedAuthInfo sqlFedAuthInfo)
        {
            sqlFedAuthInfo = null;
            string spn = null;
            string stsUrl = null;

            // Skip reading token length, since it has already been read in caller
            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo> FEDAUTHINFO token stream length = {0}", tokenLen);
            if (tokenLen < sizeof(uint))
            {
                // the token must at least contain a DWORD indicating the number of info IDs
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FEDAUTHINFO token stream length too short for CountOfInfoIDs.");
                throw SQL.ParsingErrorLength(ParsingErrorState.FedAuthInfoLengthTooShortForCountOfInfoIds, tokenLen);
            }
            if (tokenLen > TdsEnums.MaxTokenDataLength)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, tokenLen);
            }

            // read how many FedAuthInfo options there are
            uint optionsCount;
            if (stateObj.TryReadUInt32(out optionsCount) != TdsOperationStatus.Done)
            {
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> Failed to read CountOfInfoIDs in FEDAUTHINFO token stream.");
                throw SQL.ParsingError(ParsingErrorState.FedAuthInfoFailedToReadCountOfInfoIds);
            }
            tokenLen -= sizeof(uint); // remaining length is shortened since we read optCount
            if (SqlClientEventSource.Log.IsAdvancedTraceOn())
            {
                SqlClientEventSource.Log.AdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> CountOfInfoIDs = {0}", optionsCount.ToString(CultureInfo.InvariantCulture));
            }
            if (tokenLen > 0)
            {
                // read the rest of the token
                byte[] tokenData = new byte[tokenLen];
                int totalRead = 0;
                TdsOperationStatus successfulRead = stateObj.TryReadByteArray(tokenData, tokenLen, out totalRead);
                if (SqlClientEventSource.Log.IsAdvancedTraceOn())
                {
                    SqlClientEventSource.Log.AdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> Read rest of FEDAUTHINFO token stream: {0}", BitConverter.ToString(tokenData, 0, totalRead));
                }
                if (successfulRead != TdsOperationStatus.Done || totalRead != tokenLen)
                {
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> Failed to read FEDAUTHINFO token stream. Attempted to read {0} bytes, actually read {1}", tokenLen, totalRead);
                    throw SQL.ParsingError(ParsingErrorState.FedAuthInfoFailedToReadTokenStream);
                }

                // each FedAuthInfoOpt is 9 bytes:
                //    1 byte for FedAuthInfoID
                //    4 bytes for FedAuthInfoDataLen
                //    4 bytes for FedAuthInfoDataOffset
                // So this is the index in tokenData for the i-th option
                const uint optionSize = 9;

                // the total number of bytes for all FedAuthInfoOpts together
                uint totalOptionsSize = checked(optionsCount * optionSize);

                for (uint i = 0; i < optionsCount; i++)
                {
                    uint currentOptionOffset = checked(i * optionSize);

                    byte id = tokenData[currentOptionOffset];
                    uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(tokenData.AsSpan(checked((int)(currentOptionOffset + 1))));
                    uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(tokenData.AsSpan(checked((int)(currentOptionOffset + 5))));
                    if (SqlClientEventSource.Log.IsAdvancedTraceOn())
                    {
                        SqlClientEventSource.Log.AdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo> FedAuthInfoOpt: ID={0}, DataLen={1}, Offset={2}", id, dataLen.ToString(CultureInfo.InvariantCulture), dataOffset.ToString(CultureInfo.InvariantCulture));
                    }

                    // offset is measured from optCount, so subtract to make offset measured
                    // from the beginning of tokenData
                    checked
                    {
                        dataOffset -= sizeof(uint);
                    }

                    // if dataOffset points to a region within FedAuthInfoOpt or after the end of the token, throw
                    if (dataOffset < totalOptionsSize || dataOffset >= tokenLen)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FedAuthInfoDataOffset points to an invalid location.");
                        throw SQL.ParsingErrorOffset(ParsingErrorState.FedAuthInfoInvalidOffset, unchecked((int)dataOffset));
                    }

                    // try to read data and throw if the arguments are bad, meaning the server sent us a bad token
                    string data;
                    try
                    {
                        data = System.Text.Encoding.Unicode.GetString(tokenData, checked((int)dataOffset), checked((int)dataLen));
                    }
                    catch (ArgumentOutOfRangeException e)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> Failed to read FedAuthInfoData.");
                        throw SQL.ParsingError(ParsingErrorState.FedAuthInfoFailedToReadData, e);
                    }
                    catch (ArgumentException e)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FedAuthInfoData is not in unicode format.");
                        throw SQL.ParsingError(ParsingErrorState.FedAuthInfoDataNotUnicode, e);
                    }
                    SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> FedAuthInfoData: {0}", data);

                    // Store data in temporaries.
                    switch ((TdsEnums.FedAuthInfoId)id)
                    {
                        case TdsEnums.FedAuthInfoId.Spn:
                            spn = data;
                            break;

                        case TdsEnums.FedAuthInfoId.Stsurl:
                            stsUrl = data;
                            break;

                        default:
                            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> Ignoring unknown federated authentication info option: {0}", id);
                            break;
                    }
                }
            }
            else
            {
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FEDAUTHINFO token stream is not long enough to contain the data it claims to.");
                throw SQL.ParsingErrorLength(ParsingErrorState.FedAuthInfoLengthTooShortForData, tokenLen);
            }

            if (string.IsNullOrWhiteSpace(spn) || string.IsNullOrWhiteSpace(stsUrl))
            {
                // We should be receiving both stsurl and spn
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FEDAUTHINFO token stream does not contain both STSURL and SPN.");
                throw SQL.ParsingError(ParsingErrorState.FedAuthInfoDoesNotContainStsurlAndSpn);
            }

            sqlFedAuthInfo = new(spn, stsUrl);
            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo> Processed FEDAUTHINFO token stream: {0}", sqlFedAuthInfo);

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessError(byte token, TdsParserStateObject stateObj, SqlCommand command, out SqlError error)
        {
            ushort shortLen;
            byte byteLen;
            int number;
            byte state;
            byte errorClass;

            error = null;

            TdsOperationStatus result = stateObj.TryReadInt32(out number);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out state);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out errorClass);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            Debug.Assert(((errorClass >= TdsEnums.MIN_ERROR_CLASS) && token == TdsEnums.SQLERROR) ||
                          ((errorClass < TdsEnums.MIN_ERROR_CLASS) && token == TdsEnums.SQLINFO), "class and token don't match!");

            result = stateObj.TryReadUInt16(out shortLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            string message;
            result = stateObj.TryReadString(shortLen, out message);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string server;

            // MDAC bug #49307 - server sometimes does not send over server field! In those cases
            // we will use our locally cached value.
            if (byteLen == 0)
            {
                server = _server;
            }
            else
            {
                result = stateObj.TryReadString(byteLen, out server);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            string procedure;
            result = stateObj.TryReadString(byteLen, out procedure);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            int line;

            result = stateObj.TryReadInt32(out line);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            int batchIndex = -1;
            if (command != null)
            {
                batchIndex = command.GetCurrentBatchIndex();
            }
            error = new SqlError(number, state, errorClass, _server, message, procedure, line, exception: null, batchIndex: batchIndex);
            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessReturnValue(int length,
            TdsParserStateObject stateObj,
            out TdsReturnValueToken returnValueToken,
            SqlCommandColumnEncryptionSetting columnEncryptionSetting)
        {
            returnValueToken = null;
            TdsReturnValueToken rec = new TdsReturnValueToken();
            rec.length = length;        // RETURNVALUE has no token length; the sentinel is -1.
            TdsOperationStatus result = stateObj.TryReadUInt16(out _);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            byte len;
            result = stateObj.TryReadByte(out len);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            rec.parameter = null;
            if (len > 0)
            {
                result = stateObj.TryReadString(len, out rec.parameter);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // read status
            result = stateObj.TryReadByte(out _);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            uint userType;

            // Read the four-byte user type identifier.
            result = stateObj.TryReadUInt32(out userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read off the flags.
            // The first byte is ignored since it doesn't contain any interesting information.
            byte flags;
            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Check if the column is encrypted.
            if (IsColumnEncryptionSupported)
            {
                rec.IsEncrypted = (TdsEnums.IsEncrypted == (flags & TdsEnums.IsEncrypted));
            }

            // read the type
            byte tdsType;
            result = stateObj.TryReadByte(out tdsType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // read the MaxLen
            // For xml datatypes, there is no tokenLength
            int tdsLen;

            if (tdsType == TdsEnums.SQLXMLTYPE)
            {
                tdsLen = TdsEnums.SQL_USHORTVARMAXLEN;
            }
            else if (IsVarTimeTds(tdsType))
            {
                tdsLen = 0;  // placeholder until we read the scale, just make sure it's not SQL_USHORTVARMAXLEN
            }
            else if (tdsType == TdsEnums.SQLDATE)
            {
                tdsLen = 3;
            }
            else
            {
                result = TryGetTokenLength(tdsType, stateObj, out tdsLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            rec.MetaType = MetaType.GetSqlDataType(tdsType, userType, tdsLen);
            rec.DbType = rec.MetaType.SqlDbType;

            // Use the nullable wire type for return parameters.
            rec.TdsType = rec.MetaType.NullableType;
            rec.IsNullable = true;
            if (tdsLen == TdsEnums.SQL_USHORTVARMAXLEN)
            {
                rec.MetaType = MetaType.GetMaxMetaTypeFromMetaType(rec.MetaType);
            }

            if (rec.DbType == SqlDbType.Decimal)
            {
                result = stateObj.TryReadByte(out rec.precision);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                result = stateObj.TryReadByte(out rec.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (rec.MetaType.IsVarTime)
            {
                result = stateObj.TryReadByte(out rec.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (tdsType == TdsEnums.SQLUDT)
            {
                result = TryProcessUDTMetaData((TdsTypeInfo)rec, stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (tdsType == TdsEnums.SQLVECTOR)
            {
                result = stateObj.TryReadByte(out rec.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (rec.DbType == SqlDbType.Xml)
            {
                // Read schema info
                byte schemapresent;
                result = stateObj.TryReadByte(out schemapresent);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if ((schemapresent & 1) != 0)
                {
                    result = stateObj.TryReadByte(out len);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    if (rec.XmlTypeInfo is null)
                    {
                        rec.XmlTypeInfo = new TdsXmlTypeInfo();
                    }
                    if (len != 0)
                    {
                        result = stateObj.TryReadString(len, out rec.XmlTypeInfo.Database);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }

                    result = stateObj.TryReadByte(out len);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    if (len != 0)
                    {
                        result = stateObj.TryReadString(len, out rec.XmlTypeInfo.OwningSchema);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }

                    short slen;
                    result = stateObj.TryReadInt16(out slen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    if (slen != 0)
                    {
                        result = stateObj.TryReadString(slen, out rec.XmlTypeInfo.Name);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                }
            }
            else if (rec.MetaType.IsCharType && rec.MetaType.SqlDbType != SqlDbTypeExtensions.Json)
            {
                // read the collation for 8.x servers
                result = TryProcessCollation(stateObj, out rec.collation);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (rec.collation.IsUTF8)
                { // UTF8 collation
                    rec.Encoding = s_utf8EncodingWithoutBom;
                }
                else
                {
                    int codePage = GetCodePage(rec.collation, stateObj);

                    // If the column lcid is the same as the default, use the default encoder
                    if (codePage == _defaultCodePage)
                    {
                        rec.CodePage = _defaultCodePage;
                        rec.Encoding = _defaultEncoding;
                    }
                    else
                    {
                        rec.CodePage = codePage;
                        rec.Encoding = System.Text.Encoding.GetEncoding(rec.CodePage);
                    }
                }
            }

            // For encrypted parameters, read the unencrypted type and encryption information.
            if (IsColumnEncryptionSupported && rec.IsEncrypted)
            {
                result = TryProcessTceCryptoMetadata(stateObj, rec, cipherTable: null, columnEncryptionSetting: columnEncryptionSetting, isReturnValue: true);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // for now we coerce return values into a SQLVariant, not good...
            bool isNull = false;
            ulong valLen;
            result = TryProcessColumnHeaderNoNBC(rec, stateObj, out isNull, out valLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // always read as sql types
            int intlen;

            if (rec.MetaType.IsPlp)
            {
                intlen = int.MaxValue;    // If plp data, read it all
            }
            else if (valLen > (ulong)int.MaxValue)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, unchecked((int)valLen));
            }
            else
            {
                intlen = (int)valLen;
            }

            if (rec.DbType == SqlDbTypeExtensions.Vector)
            {
                rec.length = tdsLen;
            }

            if (isNull)
            {
                GetNullSqlValue(rec.Value, rec, SqlCommandColumnEncryptionSetting.Disabled, _connHandler);
            }
            else
            {
                // We should never do any decryption here, so pass disabled as the command encryption override.
                // We only read the binary value and decryption will be performed by OnReturnValue().
                result = TryReadSqlValue(rec.Value, rec, intlen, stateObj, SqlCommandColumnEncryptionSetting.Disabled, columnName: null /*Not used*/);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            returnValueToken = rec;
            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessTceCryptoMetadata(TdsParserStateObject stateObj,
            TdsTypeInfo col,
            SqlTceCipherInfoTable cipherTable,
            SqlCommandColumnEncryptionSetting columnEncryptionSetting,
            bool isReturnValue)
        {
            Debug.Assert(isReturnValue == (cipherTable == null), "Ciphertable is not set iff this is a return value");

            // Read the ordinal into cipher table
            ushort index = 0;
            uint userType;
            TdsOperationStatus result;

            // For return values there is not cipher table and no ordinal.
            if (cipherTable != null)
            {
                result = stateObj.TryReadUInt16(out index);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // validate the index (ordinal passed)
                if (index >= cipherTable.Size)
                {
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessTceCryptoMetadata|TCE> Incorrect ordinal received {0}, max tab size: {1}", index, cipherTable.Size);
                    throw SQL.ParsingErrorValue(ParsingErrorState.TceInvalidOrdinalIntoCipherInfoTable, index);
                }
            }

            // Read the user type
            result = stateObj.TryReadUInt32(out userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read the base TypeInfo
            col.BaseTypeInfo = new TdsTypeInfo();
            result = TryProcessTypeInfo(stateObj, col.BaseTypeInfo, userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read the cipher algorithm Id
            byte cipherAlgorithmId;
            result = stateObj.TryReadByte(out cipherAlgorithmId);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string cipherAlgorithmName = null;
            if (TdsEnums.CustomCipherAlgorithmId == cipherAlgorithmId)
            {
                // Custom encryption algorithm, read the name
                byte nameSize;
                result = stateObj.TryReadByte(out nameSize);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                result = stateObj.TryReadString(nameSize, out cipherAlgorithmName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // Read Encryption Type.
            byte encryptionType;
            result = stateObj.TryReadByte(out encryptionType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read Normalization Rule Version.
            byte normalizationRuleVersion;
            result = stateObj.TryReadByte(out normalizationRuleVersion);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            Debug.Assert(col.CipherMetadata == null, "col.cipherMD should be null in TryProcessTceCryptoMetadata.");

            // Check if TCE is enable and if it is set the crypto MD for the column.
            // TCE is enabled if the command is set to enabled or to resultset only and this is not a return value
            // or if it is set to use connection setting and the connection has TCE enabled.
            if ((columnEncryptionSetting == SqlCommandColumnEncryptionSetting.Enabled ||
                (columnEncryptionSetting == SqlCommandColumnEncryptionSetting.ResultSetOnly && !isReturnValue)) ||
                (columnEncryptionSetting == SqlCommandColumnEncryptionSetting.UseConnectionSetting &&
                _connHandler != null && _connHandler.ConnectionOptions != null &&
                _connHandler.ConnectionOptions.ColumnEncryptionSetting == SqlConnectionColumnEncryptionSetting.Enabled))
            {
                col.CipherMetadata = new SqlCipherMetadata(cipherTable != null ? (SqlTceCipherInfoEntry)cipherTable[index] : null,
                                                        index,
                                                        cipherAlgorithmId: cipherAlgorithmId,
                                                        cipherAlgorithmName: cipherAlgorithmName,
                                                        encryptionType: encryptionType,
                                                        normalizationRuleVersion: normalizationRuleVersion);
            }
            else
            {
                // If TCE is disabled mark the MD as not encrypted.
                col.IsEncrypted = false;
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessCollation(TdsParserStateObject stateObj, out SqlCollation collation)
        {
            TdsOperationStatus result = stateObj.TryReadUInt32(out uint info);
            if (result != TdsOperationStatus.Done)
            {
                collation = null;
                return result;
            }
            result = stateObj.TryReadByte(out byte sortId);
            if (result != TdsOperationStatus.Done)
            {
                collation = null;
                return result;
            }

            if (SqlCollation.Equals(_cachedCollation, info, sortId))
            {
                collation = _cachedCollation;
            }
            else
            {
                collation = new SqlCollation(info, sortId);
                _cachedCollation = collation;
            }

            return TdsOperationStatus.Done;
        }

        private void WriteCollation(SqlCollation collation, TdsParserStateObject stateObj)
        {
            if (collation == null)
            {
                _physicalStateObj.WriteByte(0);
            }
            else
            {
                _physicalStateObj.WriteByte(sizeof(uint) + sizeof(byte));
                WriteUnsignedInt(collation._info, _physicalStateObj);
                _physicalStateObj.WriteByte(collation._sortId);
            }
        }

        internal int GetCodePage(SqlCollation collation, TdsParserStateObject stateObj)
        {
            bool success = LocalesHelper.TryGetCodePage(collation.LCID, collation._sortId, out int codePage);

            if (!success)
            {
                ThrowUnsupportedCollationEncountered(stateObj);
            }

            Debug.Assert(codePage != 0, $"Invalid code page. codePage: {codePage}. cultureId: {collation.LCID}");

            return codePage;
        }


        internal void DrainData(TdsParserStateObject stateObj)
        {
            try
            {
                SqlDataReader.SharedState sharedState = stateObj._readerState;
                if (sharedState != null && sharedState._dataReady)
                {
                    TdsColumnMetadataToken metadata = stateObj._cleanupMetaData;
                    TdsOperationStatus result;
                    if (stateObj._partialHeaderBytesRead > 0)
                    {
                        result = stateObj.TryProcessHeader();
                        if (result != TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                    if (0 == sharedState._nextColumnHeaderToRead)
                    {
                        // i. user called read but didn't fetch anything
                        result = stateObj.Parser.TrySkipRow(stateObj._cleanupMetaData, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                    else
                    {
                        // iia.  if we still have bytes left from a partially read column, skip
                        if (sharedState._nextColumnDataToRead < sharedState._nextColumnHeaderToRead)
                        {
                            if ((sharedState._nextColumnHeaderToRead > 0) && (metadata[sharedState._nextColumnHeaderToRead - 1].MetaType.IsPlp))
                            {
                                if (stateObj._longlen != 0)
                                {
                                    result = TrySkipPlpValue(ulong.MaxValue, stateObj, out _);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        throw SQL.SynchronousCallMayNotPend();
                                    }
                                }
                            }

                            else if (0 < sharedState._columnDataBytesRemaining)
                            {
                                result = stateObj.TrySkipLongBytes(sharedState._columnDataBytesRemaining);
                                if (result != TdsOperationStatus.Done)
                                {
                                    throw SQL.SynchronousCallMayNotPend();
                                }
                            }
                        }


                        // Read the remaining values off the wire for this row
                        result = stateObj.Parser.TrySkipRow(metadata, sharedState._nextColumnHeaderToRead, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                }
                Run(RunBehavior.Clean, null, null, null, stateObj);
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            catch
            {
                _connHandler.DoomThisConnection();
                throw;
            }
        }


        internal void ThrowUnsupportedCollationEncountered(TdsParserStateObject stateObj)
        {
            stateObj.AddError(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, _server, SQLMessage.CultureIdError(), "", 0));

            if (stateObj != null)
            {
                DrainData(stateObj);

                stateObj.HasPendingData = false;
            }

            ThrowExceptionAndWarning(stateObj);
        }

        internal TdsOperationStatus TryProcessAltMetaData(int cColumns, TdsParserStateObject stateObj, out TdsColumnMetadataToken metaData)
        {
            Debug.Assert(cColumns > 0, "should have at least 1 column in altMetaData!");

            metaData = null;

            TdsColumnMetadataToken altMetaDataSet = new TdsColumnMetadataToken(cColumns, null);

            TdsOperationStatus result = stateObj.TryReadUInt16(out altMetaDataSet.id);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            byte byCols;
            result = stateObj.TryReadByte(out byCols);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            while (byCols > 0)
            {
                result = stateObj.TrySkipBytes(2);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                byCols--;
            }

            // pass 1, read the meta data off the wire
            for (int i = 0; i < cColumns; i++)
            {
                // internal meta data class
                TdsColumnMetadata col = altMetaDataSet[i];

                result = stateObj.TryReadByte(out col.op);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                result = stateObj.TryReadUInt16(out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // TCE is not applicable to AltMetadata.
                result = TryCommonProcessMetaData(stateObj, col, null, fColMD: false, columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Disabled);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (string.IsNullOrEmpty(col.column))
                {
                    // create column name from op
                    col.column = col.op switch
                    {
                        TdsEnums.AOPAVG => "avg",
                        TdsEnums.AOPCNT => "cnt",
                        TdsEnums.AOPCNTB => "cntb",
                        TdsEnums.AOPMAX => "max",
                        TdsEnums.AOPMIN => "min",
                        TdsEnums.AOPSUM => "sum",
                        TdsEnums.AOPANY => "any",
                        TdsEnums.AOPNOOP => "noop",
                        TdsEnums.AOPSTDEV => "stdev",
                        TdsEnums.AOPSTDEVP => "stdevp",
                        TdsEnums.AOPVAR => "var",
                        TdsEnums.AOPVARP => "varp",
                        _ => col.column,
                    };
                }
            }

            metaData = altMetaDataSet;
            return TdsOperationStatus.Done;
        }

        /// <summary>
        /// <para> Parses the TDS message to read single CIPHER_INFO entry.</para>
        /// </summary>
        /// <remarks>
        /// The CIPHER_INFO structure is represented as an EK_INFO structure in the TDS protocol.
        /// </remarks>
        /// <seealso href="https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-tds/b0f2c914-c5ee-4714-802a-f118edf1b33d"/>.
        internal TdsOperationStatus TryReadCipherInfoEntry(TdsParserStateObject stateObj, out SqlTceCipherInfoEntry entry)
        {
            byte cekValueCount = 0;
            entry = new SqlTceCipherInfoEntry(ordinal: 0);

            // Read the DB ID
            int dbId;
            TdsOperationStatus result = stateObj.TryReadInt32(out dbId);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read the keyID
            int keyId;
            result = stateObj.TryReadInt32(out keyId);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read the key version
            int keyVersion;
            result = stateObj.TryReadInt32(out keyVersion);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read the key MD Version
            result = stateObj.TryReadInt64(out long keyMDVersion);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read the value count
            result = stateObj.TryReadByte(out cekValueCount);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            for (int i = 0; i < cekValueCount; i++)
            {
                // Read individual CEK values
                byte[] encryptedCek;
                string keyPath;
                string keyStoreName;
                byte algorithmLength;
                string algorithmName;
                ushort shortValue;
                byte byteValue;
                int length;

                // Read the length of encrypted CEK
                result = stateObj.TryReadUInt16(out shortValue);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                length = shortValue;
                encryptedCek = new byte[length];

                // Read the actual encrypted CEK
                result = stateObj.TryReadByteArray(encryptedCek, length);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // Read the length of key store name
                result = stateObj.TryReadByte(out byteValue);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                length = byteValue;

                // And read the key store name now
                result = stateObj.TryReadString(length, out keyStoreName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // Read the length of key Path
                result = stateObj.TryReadUInt16(out shortValue);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                length = shortValue;

                // Read the key path string
                result = stateObj.TryReadString(length, out keyPath);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // Read the length of the string carrying the encryption algo
                result = stateObj.TryReadByte(out algorithmLength);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                length = (int)algorithmLength;

                // Read the string carrying the encryption algo  (eg. RSA_PKCS_OAEP)
                result = stateObj.TryReadString(length, out algorithmName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // Add this encrypted CEK blob to our list of encrypted values for the CEK
                entry.Add(encryptedCek,
                    databaseId: dbId,
                    cekId: keyId,
                    cekVersion: keyVersion,
                    cekMdVersion: unchecked((ulong)keyMDVersion),
                    keyPath: keyPath,
                    keyStoreName: keyStoreName,
                    algorithmName: algorithmName);
            }

            return TdsOperationStatus.Done;
        }

        /// <summary>
        /// <para> Parses the TDS message to read a single CIPHER_INFO table.</para>
        /// </summary>
        internal TdsOperationStatus TryProcessCipherInfoTable(TdsParserStateObject stateObj, out SqlTceCipherInfoTable cipherTable)
        {
            // Read count
            cipherTable = null;
            TdsOperationStatus result = stateObj.TryReadUInt16(out ushort tableSize);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            if (0 != tableSize)
            {
                SqlTceCipherInfoTable tempTable = new SqlTceCipherInfoTable(tableSize);

                // Read individual entries
                for (int i = 0; i < tableSize; i++)
                {
                    SqlTceCipherInfoEntry entry;
                    result = TryReadCipherInfoEntry(stateObj, out entry);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    tempTable[i] = entry;
                }

                cipherTable = tempTable;
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessMetaData(int cColumns, TdsParserStateObject stateObj, out TdsColumnMetadataToken metaData, SqlCommandColumnEncryptionSetting columnEncryptionSetting)
        {
            Debug.Assert(cColumns > 0, "should have at least 1 column in metadata!");

            // Read the cipher info table first
            SqlTceCipherInfoTable cipherTable = null;
            TdsOperationStatus result;
            if (IsColumnEncryptionSupported)
            {
                result = TryProcessCipherInfoTable(stateObj, out cipherTable);
                if (result != TdsOperationStatus.Done)
                {
                    metaData = null;
                    return result;
                }
            }

            // Read the ColumnData fields
            TdsColumnMetadataToken newMetaData = new TdsColumnMetadataToken(cColumns, cipherTable);
            for (int i = 0; i < cColumns; i++)
            {
                result = TryCommonProcessMetaData(stateObj, newMetaData[i], cipherTable, fColMD: true, columnEncryptionSetting: columnEncryptionSetting);
                if (result != TdsOperationStatus.Done)
                {
                    metaData = null;
                    return result;
                }
            }

            // DEVNOTE: cipherTable is discarded at this point since its no longer needed.
            metaData = newMetaData;
            return TdsOperationStatus.Done;
        }

        private bool IsVarTimeTds(byte tdsType) => tdsType == TdsEnums.SQLTIME || tdsType == TdsEnums.SQLDATETIME2 || tdsType == TdsEnums.SQLDATETIMEOFFSET;

        private TdsOperationStatus TryProcessTypeInfo(TdsParserStateObject stateObj, TdsTypeInfo col, UInt32 userType)
        {
            byte byteLen;
            byte tdsType;
            TdsOperationStatus result = stateObj.TryReadByte(out tdsType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            if (tdsType == TdsEnums.SQLXMLTYPE)
            {
                col.length = TdsEnums.SQL_USHORTVARMAXLEN;  //Use the same length as other plp datatypes
            }
            else if (IsVarTimeTds(tdsType))
            {
                col.length = 0;  // placeholder until we read the scale, just make sure it's not SQL_USHORTVARMAXLEN
            }
            else if (tdsType == TdsEnums.SQLDATE)
            {
                col.length = 3;
            }
            else
            {
                result = TryGetTokenLength(tdsType, stateObj, out col.length);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            col.MetaType = MetaType.GetSqlDataType(tdsType, userType, col.length);
            col.DbType = col.MetaType.SqlDbType;
            col.TdsType = (col.IsNullable ? col.MetaType.NullableType : col.MetaType.TDSType);

            if (TdsEnums.SQLUDT == tdsType)
            {
                result = TryProcessUDTMetaData(col, stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (col.length == TdsEnums.SQL_USHORTVARMAXLEN)
            {
                Debug.Assert(tdsType == TdsEnums.SQLXMLTYPE ||
                             tdsType == TdsEnums.SQLBIGVARCHAR ||
                             tdsType == TdsEnums.SQLBIGVARBINARY ||
                             tdsType == TdsEnums.SQLNVARCHAR ||
                             tdsType == TdsEnums.SQLUDT,
                             "Invalid streaming datatype");
                col.MetaType = MetaType.GetMaxMetaTypeFromMetaType(col.MetaType);
                Debug.Assert(col.MetaType.IsLong, "Max datatype not IsLong");
                col.length = int.MaxValue;
                if (tdsType == TdsEnums.SQLXMLTYPE)
                {
                    byte schemapresent;
                    result = stateObj.TryReadByte(out schemapresent);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    if ((schemapresent & 1) != 0)
                    {
                        result = stateObj.TryReadByte(out byteLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (col.XmlTypeInfo is null)
                        {
                            col.XmlTypeInfo = new TdsXmlTypeInfo();
                        }
                        if (byteLen != 0)
                        {
                            result = stateObj.TryReadString(byteLen, out col.XmlTypeInfo.Database);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        result = stateObj.TryReadByte(out byteLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (byteLen != 0)
                        {
                            result = stateObj.TryReadString(byteLen, out col.XmlTypeInfo.OwningSchema);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        short shortLen;
                        result = stateObj.TryReadInt16(out shortLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (byteLen != 0)
                        {
                            result = stateObj.TryReadString(shortLen, out col.XmlTypeInfo.Name);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }
                    }
                }
            }

            if (col.DbType == SqlDbType.Decimal)
            {
                result = stateObj.TryReadByte(out col.precision);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                result = stateObj.TryReadByte(out col.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (col.MetaType.IsVarTime)
            {
                result = stateObj.TryReadByte(out col.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                Debug.Assert(0 <= col.scale && col.scale <= 7);

                // calculate actual column length here
                // TODO: variable-length calculation needs to be encapsulated better
                switch (col.MetaType.SqlDbType)
                {
                    case SqlDbType.Time:
                        col.length = MetaType.GetTimeSizeFromScale(col.scale);
                        break;
                    case SqlDbType.DateTime2:
                        // Date in number of days (3 bytes) + time
                        col.length = 3 + MetaType.GetTimeSizeFromScale(col.scale);
                        break;
                    case SqlDbType.DateTimeOffset:
                        // Date in days (3 bytes) + offset in minutes (2 bytes) + time
                        col.length = 5 + MetaType.GetTimeSizeFromScale(col.scale);
                        break;

                    default:
                        Debug.Fail("Unknown VariableTime type!");
                        break;
                }
            }

            // read the collation for 7.x servers
            if (col.MetaType.IsCharType && (tdsType != TdsEnums.SQLXMLTYPE) && (tdsType != TdsEnums.SQLJSON))
            {
                result = TryProcessCollation(stateObj, out col.collation);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (col.collation.IsUTF8)
                { // UTF8 collation
                    col.Encoding = s_utf8EncodingWithoutBom;
                }
                else
                {
                    int codePage = GetCodePage(col.collation, stateObj);

                    if (codePage == _defaultCodePage)
                    {
                        col.CodePage = _defaultCodePage;
                        col.Encoding = _defaultEncoding;
                    }
                    else
                    {
                        col.CodePage = codePage;
                        col.Encoding = System.Text.Encoding.GetEncoding(col.CodePage);
                    }
                }
            }

            if (col.DbType == SqlDbTypeExtensions.Vector)
            {
                result = stateObj.TryReadByte(out col.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryCommonProcessMetaData(TdsParserStateObject stateObj, TdsColumnMetadata col, SqlTceCipherInfoTable cipherTable, bool fColMD, SqlCommandColumnEncryptionSetting columnEncryptionSetting)
        {
            byte byteLen;
            uint userType;

            // Read the four-byte user type identifier.
            TdsOperationStatus result = stateObj.TryReadUInt32(out userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // read flags and set appropriate flags in structure
            byte flags;
            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            col.Updatability = (byte)((flags & TdsEnums.Updatability) >> 2);
            col.IsNullable = (TdsEnums.Nullable == (flags & TdsEnums.Nullable));
            col.IsIdentity = (TdsEnums.Identity == (flags & TdsEnums.Identity));

            // read second byte of column metadata flags
            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            col.IsColumnSet = (TdsEnums.IsColumnSet == (flags & TdsEnums.IsColumnSet));

            if (fColMD && IsColumnEncryptionSupported)
            {
                col.IsEncrypted = (TdsEnums.IsEncrypted == (flags & TdsEnums.IsEncrypted));
            }

            // Read TypeInfo
            result = TryProcessTypeInfo(stateObj, col, userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read tablename if present
            if (col.MetaType.IsLong && !col.MetaType.IsPlp)
            {
                int unusedLen = 0xFFFF;      //We ignore this value
                result = TryProcessOneTable(stateObj, ref unusedLen, out col.tableName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // Read the TCE column cryptoinfo
            if (fColMD && IsColumnEncryptionSupported && col.IsEncrypted)
            {
                // If the column is encrypted, we should have a valid cipherTable
                if (cipherTable != null)
                {
                    result = TryProcessTceCryptoMetadata(stateObj, col, cipherTable, columnEncryptionSetting, isReturnValue: false);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }

            // Read the column name
            result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadString(byteLen, out col.column);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // We get too many DONE COUNTs from the server, causing too many StatementCompleted event firings.
            // We only need to fire this event when we actually have a meta data stream with 0 or more rows.
            stateObj.HasReceivedColumnMetadata = true;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessUDTMetaData(TdsTypeInfo metaData, TdsParserStateObject stateObj)
        {
            ushort shortLength;
            byte byteLength;

            // max byte size
            TdsOperationStatus result = stateObj.TryReadUInt16(out shortLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            metaData.length = shortLength;

            // database name
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (metaData.UdtTypeInfo is null)
            {
                metaData.UdtTypeInfo = new TdsUdtTypeInfo();
            }
            if (byteLength != 0)
            {
                result = stateObj.TryReadString(byteLength, out metaData.UdtTypeInfo.DatabaseName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // schema name
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (byteLength != 0)
            {
                result = stateObj.TryReadString(byteLength, out metaData.UdtTypeInfo.SchemaName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // type name
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (byteLength != 0)
            {
                result = stateObj.TryReadString(byteLength, out metaData.UdtTypeInfo.TypeName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            result = stateObj.TryReadUInt16(out shortLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (shortLength != 0)
            {
                result = stateObj.TryReadString(shortLength, out metaData.UdtTypeInfo.AssemblyQualifiedName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            return TdsOperationStatus.Done;
        }

        private void WriteUDTMetaData(object value, string database, string schema, string type,
            TdsParserStateObject stateObj)
        {
            // database
            if (string.IsNullOrEmpty(database))
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte((byte)database.Length);
                WriteString(database, stateObj);
            }

            // schema
            if (string.IsNullOrEmpty(schema))
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte((byte)schema.Length);
                WriteString(schema, stateObj);
            }

            // type
            if (string.IsNullOrEmpty(type))
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte((byte)type.Length);
                WriteString(type, stateObj);
            }
        }

        internal TdsOperationStatus TryProcessTableName(int length, TdsParserStateObject stateObj, out TdsTableName[] multiPartTableNames)
        {
            int tablesAdded = 0;

            TdsTableName[] tables = new TdsTableName[1];
            TdsTableName mpt;
            while (length > 0)
            {
                // UNDONE: BUG(?) SQL 8.003 returns two tables sometimes
                // (select orderid from orders where orderid < ?)
                // need to investigate
                TdsOperationStatus result = TryProcessOneTable(stateObj, ref length, out mpt);
                if (result != TdsOperationStatus.Done)
                {
                    multiPartTableNames = null;
                    return result;
                }
                if (tablesAdded == 0)
                {
                    tables[tablesAdded] = mpt;
                }
                else
                {
                    TdsTableName[] newTables = new TdsTableName[tables.Length + 1];
                    Array.Copy(tables, 0, newTables, 0, tables.Length);
                    newTables[tables.Length] = mpt;
                    tables = newTables;
                }

                tablesAdded++;
            }

            multiPartTableNames = tables;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessOneTable(TdsParserStateObject stateObj, ref int length, out TdsTableName tdsTableName)
        {
            ushort tableLen;
            TdsTableName mpt;
            string value;

            tdsTableName = default(TdsTableName);

            mpt = new TdsTableName();
            byte nParts;

            // Find out how many parts in the TDS stream
            TdsOperationStatus result = stateObj.TryReadByte(out nParts);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            length--;
            if (nParts == 4)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.ServerName = value;
                nParts--;
                length -= (tableLen * 2); // wide bytes
            }
            if (nParts == 3)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.CatalogName = value;
                length -= (tableLen * 2); // wide bytes
                nParts--;
            }
            if (nParts == 2)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.SchemaName = value;
                length -= (tableLen * 2); // wide bytes
                nParts--;
            }
            if (nParts == 1)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.TableName = value;
                length -= (tableLen * 2); // wide bytes
                nParts--;
            }
            Debug.Assert(nParts == 0, "ProcessTableName:Unidentified parts in the table name token stream!");

            tdsTableName = mpt;
            return TdsOperationStatus.Done;
        }

        // augments current metadata with table and key information
        private TdsOperationStatus TryProcessColInfo(TdsColumnMetadataToken columns, SqlDataReader reader, TdsParserStateObject stateObj, out TdsColumnMetadataToken metaData)
        {
            Debug.Assert(columns != null && columns.Length > 0, "no metadata available!");

            metaData = null;

            for (int i = 0; i < columns.Length; i++)
            {
                TdsColumnMetadata col = columns[i];

                TdsOperationStatus result = stateObj.TryReadByte(out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                result = stateObj.TryReadByte(out col.tableNum);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // interpret status
                byte status;
                result = stateObj.TryReadByte(out status);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                col.IsDifferentName = (TdsEnums.SQLDifferentName == (status & TdsEnums.SQLDifferentName));
                col.IsExpression = (TdsEnums.SQLExpression == (status & TdsEnums.SQLExpression));
                col.IsKey = (TdsEnums.SQLKey == (status & TdsEnums.SQLKey));
                col.IsHidden = (TdsEnums.SQLHidden == (status & TdsEnums.SQLHidden));

                // read off the base table name if it is different than the select list column name
                if (col.IsDifferentName)
                {
                    byte len;
                    result = stateObj.TryReadByte(out len);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TryReadString(len, out col.baseColumn);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                // Fixup column name - only if result of a table - that is if it was not the result of
                // an expression.
                if ((reader.TableNames != null) && (col.tableNum > 0))
                {
                    if (col.tableNum > reader.TableNames.Length)
                    {
                        throw SQL.ParsingErrorValue(ParsingErrorState.CorruptedTdsStream, col.tableNum);
                    }
                    col.tableName = reader.TableNames[col.tableNum - 1];
                }

                // MDAC 60109: expressions are readonly
                if (col.IsExpression)
                {
                    col.Updatability = 0;
                }
            }

            // set the metadata so that the stream knows some metadata info has changed
            metaData = columns;
            return TdsOperationStatus.Done;
        }

        // takes care of any per data header information:
        // for long columns, reads off textptrs, reads length, check nullability
        // for other columns, reads length, checks nullability
        // returns length and nullability
        internal TdsOperationStatus TryProcessColumnHeader(TdsTypeInfo col, TdsParserStateObject stateObj, int columnOrdinal, out bool isNull, out ulong length)
        {
            // query NBC row information first
            if (stateObj.IsNullCompressionBitSet(columnOrdinal))
            {
                isNull = true;
                // column information is not present in TDS if null compression bit is set, return now
                length = 0;
                return TdsOperationStatus.Done;
            }

            return TryProcessColumnHeaderNoNBC(col, stateObj, out isNull, out length);
        }

        private TdsOperationStatus TryProcessColumnHeaderNoNBC(TdsTypeInfo col, TdsParserStateObject stateObj, out bool isNull, out ulong length)
        {
            if (col.MetaType.IsLong && !col.MetaType.IsPlp)
            {
                if (stateObj.IsSnapshotContinuing())
                {
                    length = (ulong)stateObj.GetSnapshotStorageLength<byte>();
                    isNull = length == 0;
                    return TdsOperationStatus.Done;
                }
                //
                // we don't care about TextPtrs, simply go after the data after it
                //
                byte textPtrLen;
                TdsOperationStatus result = stateObj.TryReadByte(out textPtrLen);
                if (result != TdsOperationStatus.Done)
                {
                    isNull = false;
                    length = 0;
                    return result;
                }

                if (0 != textPtrLen)
                {
                    // read past text pointer
                    result = stateObj.TrySkipBytes(textPtrLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        isNull = false;
                        length = 0;
                        return result;
                    }

                    // read past timestamp
                    result = stateObj.TrySkipBytes(TdsEnums.TEXT_TIME_STAMP_LEN);
                    if (result != TdsOperationStatus.Done)
                    {
                        isNull = false;
                        length = 0;
                        return result;
                    }

                    isNull = false;
                    return TryGetDataLength(col, stateObj, out length);
                }
                else
                {
                    isNull = true;
                    length = 0;
                    return TdsOperationStatus.Done;
                }
            }
            else
            {
                // non-blob columns
                ulong longlen;
                TdsOperationStatus result = TryGetDataLength(col, stateObj, out longlen);
                if (result != TdsOperationStatus.Done)
                {
                    isNull = false;
                    length = 0;
                    return result;
                }

                isNull = IsNull(col.MetaType, longlen);
                length = (isNull ? 0 : longlen);
                return TdsOperationStatus.Done;
            }
        }

        // assumes that the current position is at the start of an altrow!
        internal TdsOperationStatus TryGetAltRowId(TdsParserStateObject stateObj, out int id)
        {
            // skip over ALTROW token
            byte token;
            TdsOperationStatus result = stateObj.TryReadByte(out token);
            if (result != TdsOperationStatus.Done)
            {
                id = 0;
                return result;
            }

            Debug.Assert((token == TdsEnums.SQLALTROW), "");

            // Start a fresh row - disable NBC since Alt Rows are never compressed
            result = stateObj.TryStartNewRow(isNullCompressed: false);
            if (result != TdsOperationStatus.Done)
            {
                id = 0;
                return result;
            }

            ushort shortId;
            result = stateObj.TryReadUInt16(out shortId);
            if (result != TdsOperationStatus.Done)
            {
                id = 0;
                return result;
            }

            id = shortId;
            return TdsOperationStatus.Done;
        }

        // Used internally by BulkCopy only
        private TdsOperationStatus TryProcessRow(TdsColumnMetadataToken columns, object[] buffer, int[] map, TdsParserStateObject stateObj)
        {
            SqlBuffer data = new SqlBuffer();

            for (int i = 0; i < columns.Length; i++)
            {
                TdsColumnMetadata md = columns[i];
                Debug.Assert(md != null, "_SqlMetaData should not be null for column " + i.ToString(CultureInfo.InvariantCulture));

                bool isNull;
                ulong len;

                TdsOperationStatus result = TryProcessColumnHeader(md, stateObj, i, out isNull, out len);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (isNull)
                {
                    GetNullSqlValue(data, md, SqlCommandColumnEncryptionSetting.Disabled /*Column Encryption Disabled for Bulk Copy*/, _connHandler);
                    buffer[map[i]] = data.SqlValue;
                }
                else
                {
                    // We only read up to 2Gb. Throw if data is larger. Very large data
                    // should be read in chunks in sequential read mode
                    // For Plp columns, we may have gotten only the length of the first chunk
                    result = TryReadSqlValue(data, md, md.MetaType.IsPlp ? (int.MaxValue) : (int)len, stateObj,
                        SqlCommandColumnEncryptionSetting.Disabled /*Column Encryption Disabled for Bulk Copy*/,
                        md.column);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    buffer[map[i]] = data.SqlValue;
                    if (stateObj._longlen != 0)
                    {
                        throw new SqlTruncateException(StringsHelper.GetString(Strings.SqlMisc_TruncationMaxDataMessage));
                    }
                }
                data.Clear();
            }

            return TdsOperationStatus.Done;
        }

        /// <summary>
        /// Determines if a column value should be transparently decrypted (based on SqlCommand and Connection String settings).
        /// </summary>
        /// <returns>true if the value should be transparently decrypted, false otherwise</returns>
        internal static bool ShouldHonorTceForRead(
            SqlCommandColumnEncryptionSetting columnEncryptionSetting,
            SqlConnectionInternal connection)
        {
            // Command leve setting trumps all
            switch (columnEncryptionSetting)
            {
                case SqlCommandColumnEncryptionSetting.Disabled:
                    return false;
                case SqlCommandColumnEncryptionSetting.Enabled:
                    return true;
                case SqlCommandColumnEncryptionSetting.ResultSetOnly:
                    return true;
                default:
                    // Check connection level setting!
                    Debug.Assert(SqlCommandColumnEncryptionSetting.UseConnectionSetting == columnEncryptionSetting,
                        "Unexpected value for command level override");
                    return (connection != null && connection.ConnectionOptions != null
                        && connection.ConnectionOptions.ColumnEncryptionSetting == SqlConnectionColumnEncryptionSetting.Enabled);
            }
        }

        internal static object GetNullSqlValue(SqlBuffer nullVal,
            TdsTypeInfo md,
            SqlCommandColumnEncryptionSetting columnEncryptionSetting,
            SqlConnectionInternal connection)
        {
            SqlDbType type = md.DbType;

            if (type == SqlDbType.VarBinary && // if its a varbinary
                md.IsEncrypted &&// and encrypted
                ShouldHonorTceForRead(columnEncryptionSetting, connection))
            {
                type = md.BaseTypeInfo.DbType; // the use the actual (plaintext) type
            }

            switch (type)
            {
                case SqlDbType.Real:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Single);
                    break;

                case SqlDbType.Float:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Double);
                    break;

                case SqlDbType.Udt:
                case SqlDbType.Binary:
                case SqlDbType.VarBinary:
                case SqlDbType.Image:
                    nullVal.SqlBinary = SqlBinary.Null;
                    break;

                case SqlDbType.UniqueIdentifier:
                    nullVal.SqlGuid = SqlGuid.Null;
                    break;

                case SqlDbType.Bit:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Boolean);
                    break;

                case SqlDbType.TinyInt:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Byte);
                    break;

                case SqlDbType.SmallInt:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Int16);
                    break;

                case SqlDbType.Int:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Int32);
                    break;

                case SqlDbType.BigInt:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Int64);
                    break;

                case SqlDbType.Char:
                case SqlDbType.VarChar:
                case SqlDbType.NChar:
                case SqlDbType.NVarChar:
                case SqlDbType.Text:
                case SqlDbType.NText:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.String);
                    break;

                case SqlDbType.Decimal:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Decimal);
                    break;

                case SqlDbType.DateTime:
                case SqlDbType.SmallDateTime:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.DateTime);
                    break;

                case SqlDbType.Money:
                case SqlDbType.SmallMoney:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Money);
                    break;

                case SqlDbType.Variant:
                    // DBNull.Value will have to work here
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Empty);
                    break;

                case SqlDbType.Xml:
                    nullVal.SqlCachedBuffer = SqlCachedBuffer.Null;
                    break;

                case SqlDbType.Date:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Date);
                    break;

                case SqlDbType.Time:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Time);
                    break;

                case SqlDbType.DateTime2:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.DateTime2);
                    break;

                case SqlDbType.DateTimeOffset:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.DateTimeOffset);
                    break;

                case SqlDbType.Timestamp:
                    if (!LocalAppContextSwitches.LegacyRowVersionNullBehavior)
                    {
                        nullVal.SetToNullOfType(SqlBuffer.StorageType.SqlBinary);
                    }
                    break;

                case SqlDbTypeExtensions.Json:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Json);
                    break;

                case SqlDbTypeExtensions.Vector:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Vector);
                    nullVal.SetVectorInfo(MetaType.GetVectorElementCount(md.length, md.scale), md.scale, true);
                    break;

                default:
                    Debug.Fail("unknown null sqlType!" + md.DbType.ToString());
                    break;
            }

            return nullVal;
        }

        internal TdsOperationStatus TrySkipRow(TdsColumnMetadataToken columns, TdsParserStateObject stateObj)
        {
            return TrySkipRow(columns, 0, stateObj);
        }

        internal TdsOperationStatus TrySkipRow(TdsColumnMetadataToken columns, int startCol, TdsParserStateObject stateObj)
        {
            for (int i = startCol; i < columns.Length; i++)
            {
                TdsColumnMetadata md = columns[i];

                TdsOperationStatus result = TrySkipValue(md, i, stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }
            return TdsOperationStatus.Done;
        }

        /// <summary>
        /// This method skips bytes of a single column value from the media. It supports NBCROW and handles all types of values, including PLP and long
        /// </summary>
        internal TdsOperationStatus TrySkipValue(TdsTypeInfo md, int columnOrdinal, TdsParserStateObject stateObj)
        {
            if (stateObj.IsNullCompressionBitSet(columnOrdinal))
            {
                return TdsOperationStatus.Done;
            }

            TdsOperationStatus result;
            if (md.MetaType.IsPlp)
            {
                result = TrySkipPlpValue(ulong.MaxValue, stateObj, out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }
            else if (md.MetaType.IsLong)
            {
                Debug.Assert(!md.MetaType.IsPlp, "Plp types must be handled using SkipPlpValue");

                byte textPtrLen;
                result = stateObj.TryReadByte(out textPtrLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (0 != textPtrLen)
                {
                    result = stateObj.TrySkipBytes(textPtrLen + TdsEnums.TEXT_TIME_STAMP_LEN);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    int length;
                    result = TryGetTokenLength(md.TdsType, stateObj, out length);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TrySkipBytes(length);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }
            else
            {
                int length;
                result = TryGetTokenLength(md.TdsType, stateObj, out length);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // if false, no value to skip - it's null
                if (!IsNull(md.MetaType, (ulong)length))
                {
                    result = stateObj.TrySkipBytes(length);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }

            return TdsOperationStatus.Done;
        }

        private bool IsNull(MetaType mt, ulong length)
        {
            // null bin and char types have a length of -1 to represent null
            if (mt.IsPlp)
            {
                return (TdsEnums.SQL_PLP_NULL == length);
            }

            // HOTFIX #50000415: for image/text, 0xFFFF is the length, not representing null
            if ((TdsEnums.VARNULL == length) && !mt.IsLong)
            {
                return true;
            }

            // other types have a length of 0 to represent null
            // long and non-PLP types will always return false because these types are either char or binary
            // this is expected since for long and non-plp types isnull is checked based on textptr field and not the length
            return ((TdsEnums.FIXEDNULL == length) && !mt.IsCharType && !mt.IsBinType);
        }

        private TdsOperationStatus TryReadSqlStringValue(SqlBuffer value, byte type, int length, Encoding encoding, bool isPlp, TdsParserStateObject stateObj)
        {
            TdsOperationStatus result;
            switch (type)
            {
                case TdsEnums.SQLCHAR:
                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLVARCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    // If bigvarchar(max), we only read the first chunk here,
                    // expecting the caller to read the rest
                    if (encoding == null)
                    {
                        // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
                        // 7.0 has no support for multiple code pages in data - single code page support only
                        encoding = _defaultEncoding;
                    }
                    string stringValue;
                    result = stateObj.TryReadStringWithEncoding(length, encoding, isPlp, out stringValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToString(stringValue);
                    break;

                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                    {
                        string s = null;

                        if (isPlp)
                        {
                            result = TryReadPlpUnicodeCharsWithContinue(
                                stateObj,
                                length,
                                out string resultString
                            );

                            if (result == TdsOperationStatus.Done)
                            {
                                s = resultString;
                            }
                            else
                            {
                                return result;
                            }
                        }
                        else
                        {
                            result = stateObj.TryReadString(length >> 1, out s);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        value.SetToString(s);
                        break;
                    }

                default:
                    Debug.Fail("Unknown tds type for SqlString!" + type.ToString(CultureInfo.InvariantCulture));
                    break;
            }

            return TdsOperationStatus.Done;
        }

        /// <summary>
        /// Deserializes the unencrypted bytes into a value based on the target type info.
        /// </summary>
        internal bool DeserializeUnencryptedValue(SqlBuffer value, byte[] unencryptedBytes, TdsTypeInfo md, TdsParserStateObject stateObj, byte normalizationVersion)
        {
            if (normalizationVersion != 0x01)
            {
                throw SQL.UnsupportedNormalizationVersion(normalizationVersion);
            }

            byte tdsType = md.BaseTypeInfo.TdsType;
            int length = unencryptedBytes.Length;

            // For normalized types, the length and scale of the actual type might be different than the value's.
            int denormalizedLength = md.BaseTypeInfo.length;
            byte denormalizedScale = md.BaseTypeInfo.scale;

            Debug.Assert(false == md.BaseTypeInfo.IsEncrypted, "Double encryption detected");
            //DEVNOTE: When modifying the following routines (for deserialization) please pay attention to
            // deserialization code in DecryptWithKey () method and modify it accordingly.
            switch (tdsType)
            {
                // We normalize to allow conversion across data types. All data types below are serialized into a BIGINT.
                case TdsEnums.SQLBIT:
                case TdsEnums.SQLBITN:
                case TdsEnums.SQLINTN:
                case TdsEnums.SQLINT1:
                case TdsEnums.SQLINT2:
                case TdsEnums.SQLINT4:
                case TdsEnums.SQLINT8:
                    Debug.Assert(length == 8, "invalid length for SqlInt64 type!");
                    byte byteValue;
                    long longValue;

                    if (unencryptedBytes.Length != 8)
                    {
                        return false;
                    }

                    longValue = BinaryPrimitives.ReadInt64LittleEndian(unencryptedBytes);

                    if (tdsType == TdsEnums.SQLBIT ||
                        tdsType == TdsEnums.SQLBITN)
                    {
                        value.Boolean = (longValue != 0);
                        break;
                    }

                    if (tdsType == TdsEnums.SQLINT1 || denormalizedLength == 1)
                    {
                        value.Byte = (byte)longValue;
                    }
                    else if (tdsType == TdsEnums.SQLINT2 || denormalizedLength == 2)
                    {
                        value.Int16 = (Int16)longValue;
                    }
                    else if (tdsType == TdsEnums.SQLINT4 || denormalizedLength == 4)
                    {
                        value.Int32 = (Int32)longValue;
                    }
                    else
                    {
                        value.Int64 = longValue;
                    }

                    break;

                case TdsEnums.SQLFLTN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLFLT4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLFLT8;
                    }

                case TdsEnums.SQLFLT4:
                    Debug.Assert(length == 4, "invalid length for SqlSingle type!");
                    float singleValue;
                    if (unencryptedBytes.Length != 4)
                    {
                        return false;
                    }

                    singleValue = BitConverterCompatible.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(unencryptedBytes));
                    value.Single = singleValue;
                    break;

                case TdsEnums.SQLFLT8:
                    double doubleValue;
                    if (unencryptedBytes.Length != 8)
                    {
                        return false;
                    }

                    doubleValue = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(unencryptedBytes));
                    value.Double = doubleValue;
                    break;

                // We normalize to allow conversion across data types. SMALLMONEY is serialized into a MONEY.
                case TdsEnums.SQLMONEYN:
                case TdsEnums.SQLMONEY4:
                case TdsEnums.SQLMONEY:
                    {
                        int mid;
                        uint lo;

                        if (unencryptedBytes.Length != 8)
                        {
                            return false;
                        }

                        mid = BinaryPrimitives.ReadInt32LittleEndian(unencryptedBytes);
                        lo = BinaryPrimitives.ReadUInt32LittleEndian(unencryptedBytes.AsSpan(4));

                        long l = (((long)mid) << 0x20) + ((long)lo);
                        value.SetToMoney(l, isSmallMoney: tdsType == TdsEnums.SQLMONEY4 ||
                            (tdsType == TdsEnums.SQLMONEYN && denormalizedLength == 4));
                        break;
                    }

                case TdsEnums.SQLDATETIMN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLDATETIM4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLDATETIME;
                    }

                case TdsEnums.SQLDATETIM4:
                    ushort daypartShort, timepartShort;
                    if (unencryptedBytes.Length != 4)
                    {
                        return false;
                    }

                    daypartShort = (UInt16)((unencryptedBytes[1] << 8) + unencryptedBytes[0]);
                    timepartShort = (UInt16)((unencryptedBytes[3] << 8) + unencryptedBytes[2]);
                    value.SetToDateTime(daypartShort, timepartShort * SqlDateTime.SQLTicksPerMinute);
                    break;

                case TdsEnums.SQLDATETIME:
                    int daypart;
                    uint timepart;
                    if (unencryptedBytes.Length != 8)
                    {
                        return false;
                    }

                    daypart = BinaryPrimitives.ReadInt32LittleEndian(unencryptedBytes);
                    timepart = BinaryPrimitives.ReadUInt32LittleEndian(unencryptedBytes.AsSpan(4));
                    value.SetToDateTime(daypart, (int)timepart);
                    break;

                case TdsEnums.SQLUNIQUEID:
                    {
                        Debug.Assert(length == 16, "invalid length for SqlGuid type!");
#if NET
                        value.SqlGuid = new SqlGuid(unencryptedBytes);   // doesn't copy the byte array
#else
                        value.SqlGuid = SqlTypeWorkarounds.ByteArrayToSqlGuid(unencryptedBytes);
#endif
                        break;
                    }

                case TdsEnums.SQLBINARY:
                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLVARBINARY:
                case TdsEnums.SQLIMAGE:
                    {
                        // Note: Better not come here with plp data!!
                        Debug.Assert(length <= TdsEnums.MAXSIZE, "Plp data decryption attempted");

                        // If this is a fixed length type, pad with zeros to get to the fixed length size.
                        if (tdsType == TdsEnums.SQLBINARY || tdsType == TdsEnums.SQLBIGBINARY)
                        {
                            byte[] bytes = new byte[md.BaseTypeInfo.length];
                            Buffer.BlockCopy(unencryptedBytes, 0, bytes, 0, unencryptedBytes.Length);
                            unencryptedBytes = bytes;
                        }

#if NET
                        value.SqlBinary = new SqlBinary(unencryptedBytes);   // doesn't copy the byte array
#else
                        value.SqlBinary = SqlTypeWorkarounds.ByteArrayToSqlBinary(unencryptedBytes);
#endif
                        break;
                    }

                case TdsEnums.SQLDECIMALN:
                case TdsEnums.SQLNUMERICN:
                    // Check the sign from the first byte.
                    int index = 0;
                    byteValue = unencryptedBytes[index++];
                    bool fPositive = (1 == byteValue);

                    // Now read the 4 next integers which contain the actual value.
                    length = checked((int)length - 1);
                    Span<int> bits = stackalloc int[4];
                    int decLength = length >> 2;
                    ReadOnlySpan<byte> span = unencryptedBytes.AsSpan();
                    for (int i = 0; i < decLength; i++)
                    {
                        // up to 16 bytes of data following the sign byte
                        bits[i] = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(index));
                        index += 4;
                    }
                    value.SetToDecimal(md.BaseTypeInfo.precision, md.BaseTypeInfo.scale, fPositive, bits);
                    break;

                case TdsEnums.SQLCHAR:
                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLVARCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    {
                        System.Text.Encoding encoding = md.BaseTypeInfo.Encoding;

                        if (encoding == null)
                        {
                            encoding = _defaultEncoding;
                        }

                        if (encoding == null)
                        {
                            ThrowUnsupportedCollationEncountered(stateObj);
                        }

                        string strValue = encoding.GetString(unencryptedBytes, 0, length);

                        // If this is a fixed length type, pad with spaces to get to the fixed length size.
                        if (tdsType == TdsEnums.SQLCHAR || tdsType == TdsEnums.SQLBIGCHAR)
                        {
                            strValue = strValue.PadRight(md.BaseTypeInfo.length);
                        }

                        value.SetToString(strValue);
                        break;
                    }

                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                    {
                        string strValue = System.Text.Encoding.Unicode.GetString(unencryptedBytes, 0, length);

                        // If this is a fixed length type, pad with spaces to get to the fixed length size.
                        if (tdsType == TdsEnums.SQLNCHAR)
                        {
                            strValue = strValue.PadRight(md.BaseTypeInfo.length / ADP.CharSize);
                        }

                        value.SetToString(strValue);
                        break;
                    }

                case TdsEnums.SQLDATE:
                    Debug.Assert(length == 3, "invalid length for date type!");
                    value.SetToDate(unencryptedBytes);
                    break;

                case TdsEnums.SQLTIME:
                    // We normalize to maximum precision to allow conversion across different precisions.
                    Debug.Assert(length == 5, "invalid length for time type!");
                    value.SetToTime(unencryptedBytes, TdsEnums.MAX_TIME_SCALE, denormalizedScale);
                    break;

                case TdsEnums.SQLDATETIME2:
                    // We normalize to maximum precision to allow conversion across different precisions.
                    Debug.Assert(length == 8, "invalid length for datetime2 type!");
                    value.SetToDateTime2(unencryptedBytes, TdsEnums.MAX_TIME_SCALE, denormalizedScale);
                    break;

                case TdsEnums.SQLDATETIMEOFFSET:
                    // We normalize to maximum precision to allow conversion across different precisions.
                    Debug.Assert(length == 10, "invalid length for datetimeoffset type!");
                    value.SetToDateTimeOffset(unencryptedBytes, TdsEnums.MAX_TIME_SCALE, denormalizedScale);
                    break;

                default:
                    MetaType metaType = md.BaseTypeInfo.MetaType;

                    // If we don't have a metatype already, construct one to get the proper type name.
                    if (metaType == null)
                    {
                        metaType = MetaType.GetSqlDataType(tdsType, userType: 0, length: length);
                    }

                    throw SQL.UnsupportedDatatypeEncryption(metaType.TypeName);
            }

            return true;
        }

        internal TdsOperationStatus TryReadSqlValue(SqlBuffer value,
            TdsTypeInfo md,
            int length,
            TdsParserStateObject stateObj,
            SqlCommandColumnEncryptionSetting columnEncryptionOverride,
            string columnName,
            SqlCommand command = null)
        {
            bool isPlp = md.MetaType.IsPlp;
            byte tdsType = md.TdsType;
            TdsOperationStatus result;

            Debug.Assert(isPlp || !IsNull(md.MetaType, (ulong)length), "null value should not get here!");
            if (isPlp)
            {
                // We must read the column value completely, no matter what length is passed in
                length = int.MaxValue;
            }

            //DEVNOTE: When modifying the following routines (for deserialization) please pay attention to
            // deserialization code in DecryptWithKey () method and modify it accordingly.
            switch (tdsType)
            {
                case TdsEnums.SQLDECIMALN:
                case TdsEnums.SQLNUMERICN:
                    result = TryReadSqlDecimal(value, length, md.precision, md.scale, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLUDT:
                case TdsEnums.SQLBINARY:
                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLVARBINARY:
                case TdsEnums.SQLIMAGE:
                    byte[] b = null;

                    result = stateObj.TryReadByteArrayWithContinue(length, isPlp, out b);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    if (md.IsEncrypted
                        && (columnEncryptionOverride == SqlCommandColumnEncryptionSetting.Enabled
                            || columnEncryptionOverride == SqlCommandColumnEncryptionSetting.ResultSetOnly
                            || (columnEncryptionOverride == SqlCommandColumnEncryptionSetting.UseConnectionSetting
                                && _connHandler != null && _connHandler.ConnectionOptions != null
                                && _connHandler.ConnectionOptions.ColumnEncryptionSetting == SqlConnectionColumnEncryptionSetting.Enabled)))
                    {
                        try
                        {
                            // CipherInfo is present, decrypt and read
                            byte[] unencryptedBytes = SqlSecurityUtility.DecryptWithKey(b, md.CipherMetadata, _connHandler.Connection, command);

                            if (unencryptedBytes != null)
                            {
                                DeserializeUnencryptedValue(value, unencryptedBytes, md, stateObj, md.NormalizationRuleVersion);
                            }
                        }
                        catch (Exception e)
                        {
                            if (stateObj is not null)
                            {
                                // Throwing an exception here circumvents the normal pending data checks and cleanup processes,
                                // so we need to ensure the appropriate state. Increment the _nextColumnDataToRead index because
                                // we already read the encrypted column data; Otherwise we'll double count and attempt to drain a
                                // corresponding number of bytes a second time. We don't want the rest of the pending data to
                                // interfere with future operations, so we must drain it. Set HasPendingData to false to indicate
                                // that we successfully drained the data.

                                // The SqlDataReader also maintains a state called dataReady. We need to set that to false if we've
                                // drained the data off the connection. Otherwise, a consumer that catches the exception may
                                // continue to use the reader and will timeout waiting to read data that doesn't exist.

                                // Order matters here. Must increment column before draining data.
                                // Update state objects after draining data.



                                if (stateObj._readerState != null)
                                {
                                    stateObj._readerState._nextColumnDataToRead++;
                                }

                                DrainData(stateObj);

                                if (stateObj._readerState != null)
                                {
                                    stateObj._readerState._dataReady = false;
                                }

                                stateObj.HasPendingData = false;

                            }
                            throw SQL.ColumnDecryptionFailed(columnName, null, e);
                        }
                    }
                    else
                    {
#if NET
                        value.SqlBinary = SqlBinary.WrapBytes(b); // doesn't copy the byte array
#else
                        value.SqlBinary = SqlTypeWorkarounds.ByteArrayToSqlBinary(b);
#endif
                    }
                    break;

                case TdsEnums.SQLVECTOR:
                    // Vector data is read as non-plp binary value.
                    // This is same as reading varbinary(8000).
                    result = stateObj.TryReadByteArrayWithContinue(length, isPlp: false, out b);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    // Internally, we use Sqlbinary to deal with varbinary data and store it in
                    // SqlBuffer as SqlBinary value.
#if NET
                    value.SqlBinary = SqlBinary.WrapBytes(b);
#else
                    value.SqlBinary = SqlTypeWorkarounds.ByteArrayToSqlBinary(b);
#endif

                    // Extract the metadata from the payload and set it as the vector attributes
                    // in the SqlBuffer. This metadata is further used when constructing a SqlVector
                    // object from binary payload.
                    int elementCount = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(2));
                    byte elementType = b[4];
                    value.SetVectorInfo(elementCount, elementType, false);
                    break;

                case TdsEnums.SQLCHAR:
                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLVARCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                    result = TryReadSqlStringValue(value, tdsType, length, md.Encoding, isPlp, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLJSON:
                    result = stateObj.TryReadByteArrayWithContinue(length, isPlp, out byte[] utf8Json);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToJson(utf8Json);
                    break;

                case TdsEnums.SQLXMLTYPE:
                    // We store SqlCachedBuffer here, so that we can return either SqlBinary, SqlString or SqlXmlReader.
                    SqlCachedBuffer sqlBuf;
                    result = SqlCachedBuffer.TryCreate(md, this, stateObj, out sqlBuf);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    value.SqlCachedBuffer = sqlBuf;
                    break;

                case TdsEnums.SQLDATE:
                case TdsEnums.SQLTIME:
                case TdsEnums.SQLDATETIME2:
                case TdsEnums.SQLDATETIMEOFFSET:
                    result = TryReadSqlDateTime(value, tdsType, length, md.scale, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                default:
                    Debug.Assert(!isPlp, "ReadSqlValue calling ReadSqlValueInternal with plp data");
                    result = TryReadSqlValueInternal(value, tdsType, length, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;
            }

            Debug.Assert((stateObj._longlen == 0) && (stateObj._longlenleft == 0), "ReadSqlValue did not read plp field completely, longlen =" + stateObj._longlen.ToString((IFormatProvider)null) + ",longlenleft=" + stateObj._longlenleft.ToString((IFormatProvider)null));
            return TdsOperationStatus.Done;
        }

        // length originates as a single byte on the wire (nullable datetime length prefix),
        // but is kept as int to match the TDS parsing API surface where all lengths are int.
        // Using byte here would require casts at all call sites and silently truncate values
        // from the sql_variant path where lenData is computed arithmetically.
        private TdsOperationStatus TryReadSqlDateTime(SqlBuffer value, byte tdsType, int length, byte scale, TdsParserStateObject stateObj)
        {
            // DateTimeOffset is the largest datetime type at 10 bytes (5 time + 3 date + 2 offset).
            // Reject anything larger to prevent heap allocation from spoofed metadata.
            if (length < 0 || length > TdsEnums.MaxDateTimeLength)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
            }

            Span<byte> datetimeBuffer = stackalloc byte[TdsEnums.MaxDateTimeLength];

            TdsOperationStatus result = stateObj.TryReadByteArray(datetimeBuffer, length);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            ReadOnlySpan<byte> dateTimeData = datetimeBuffer.Slice(0, length);
            switch (tdsType)
            {
                case TdsEnums.SQLDATE:
                    Debug.Assert(length == 3, "invalid length for date type!");
                    value.SetToDate(dateTimeData);
                    break;

                case TdsEnums.SQLTIME:
                    Debug.Assert(3 <= length && length <= 5, "invalid length for time type!");
                    value.SetToTime(dateTimeData, scale, scale);
                    break;

                case TdsEnums.SQLDATETIME2:
                    Debug.Assert(6 <= length && length <= 8, "invalid length for datetime2 type!");
                    value.SetToDateTime2(dateTimeData, scale, scale);
                    break;

                case TdsEnums.SQLDATETIMEOFFSET:
                    Debug.Assert(8 <= length && length <= 10, "invalid length for datetimeoffset type!");
                    value.SetToDateTimeOffset(dateTimeData, scale, scale);
                    break;

                default:
                    Debug.Fail("ReadSqlDateTime is called with the wrong tdsType");
                    break;
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadSqlValueInternal(SqlBuffer value, byte tdsType, int length, TdsParserStateObject stateObj)
        {
            TdsOperationStatus result;
            switch (tdsType)
            {
                case TdsEnums.SQLBIT:
                case TdsEnums.SQLBITN:
                    Debug.Assert(length == 1, "invalid length for SqlBoolean type!");
                    byte byteValue;
                    result = stateObj.TryReadByte(out byteValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Boolean = (byteValue != 0);
                    break;

                case TdsEnums.SQLINTN:
                    if (length == 1)
                    {
                        goto case TdsEnums.SQLINT1;
                    }
                    else if (length == 2)
                    {
                        goto case TdsEnums.SQLINT2;
                    }
                    else if (length == 4)
                    {
                        goto case TdsEnums.SQLINT4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLINT8;
                    }

                case TdsEnums.SQLINT1:
                    Debug.Assert(length == 1, "invalid length for SqlByte type!");
                    result = stateObj.TryReadByte(out byteValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Byte = byteValue;
                    break;

                case TdsEnums.SQLINT2:
                    Debug.Assert(length == 2, "invalid length for SqlInt16 type!");
                    short shortValue;
                    result = stateObj.TryReadInt16(out shortValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Int16 = shortValue;
                    break;

                case TdsEnums.SQLINT4:
                    Debug.Assert(length == 4, "invalid length for SqlInt32 type!");
                    int intValue;
                    result = stateObj.TryReadInt32(out intValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Int32 = intValue;
                    break;

                case TdsEnums.SQLINT8:
                    Debug.Assert(length == 8, "invalid length for SqlInt64 type!");
                    long longValue;
                    result = stateObj.TryReadInt64(out longValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Int64 = longValue;
                    break;

                case TdsEnums.SQLFLTN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLFLT4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLFLT8;
                    }

                case TdsEnums.SQLFLT4:
                    Debug.Assert(length == 4, "invalid length for SqlSingle type!");
                    float singleValue;
                    result = stateObj.TryReadSingle(out singleValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Single = singleValue;
                    break;

                case TdsEnums.SQLFLT8:
                    Debug.Assert(length == 8, "invalid length for SqlDouble type!");
                    double doubleValue;
                    result = stateObj.TryReadDouble(out doubleValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Double = doubleValue;
                    break;

                case TdsEnums.SQLMONEYN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLMONEY4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLMONEY;
                    }

                case TdsEnums.SQLMONEY:
                    {
                        int mid;
                        uint lo;

                        result = stateObj.TryReadInt32(out mid);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        result = stateObj.TryReadUInt32(out lo);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        long l = (((long)mid) << 0x20) + ((long)lo);

                        value.SetToMoney(l);
                        break;
                    }

                case TdsEnums.SQLMONEY4:
                    result = stateObj.TryReadInt32(out intValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToMoney(intValue, isSmallMoney: true);
                    break;

                case TdsEnums.SQLDATETIMN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLDATETIM4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLDATETIME;
                    }

                case TdsEnums.SQLDATETIM4:
                    ushort daypartShort, timepartShort;
                    result = stateObj.TryReadUInt16(out daypartShort);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TryReadUInt16(out timepartShort);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToDateTime(daypartShort, timepartShort * SqlDateTime.SQLTicksPerMinute);
                    break;

                case TdsEnums.SQLDATETIME:
                    int daypart;
                    uint timepart;
                    result = stateObj.TryReadInt32(out daypart);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TryReadUInt32(out timepart);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToDateTime(daypart, (int)timepart);
                    break;

                case TdsEnums.SQLUNIQUEID:
                    {
                        Debug.Assert(length == GUID_SIZE, "invalid length for SqlGuid type!");

#if NET
                        Span<byte> b = stackalloc byte[GUID_SIZE];
#else
                        byte[] b = (_tempGuidBytes ??= new byte[GUID_SIZE]);
#endif
                        result = stateObj.TryReadByteArray(b, length);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        value.Guid = new Guid(b);
                        break;
                    }

                case TdsEnums.SQLBINARY:
                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLVARBINARY:
                case TdsEnums.SQLIMAGE:
                case TdsEnums.SQLVECTOR:
                    {
                        // Note: Better not come here with plp data!!
                        if (length < 0 || length > TdsEnums.MAXSIZE)
                        {
                            throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
                        }
                        result = stateObj.TryReadByteArrayWithContinue(length, isPlp: false, out byte[] b);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

#if NET
                        value.SqlBinary = SqlBinary.WrapBytes(b); // doesn't copy the byte array
#else
                        value.SqlBinary = SqlTypeWorkarounds.ByteArrayToSqlBinary(b);
#endif
                        break;
                    }

                case TdsEnums.SQLVARIANT:
                    result = TryReadSqlVariant(value, length, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                default:
                    Debug.Fail("Unknown SqlType!" + tdsType.ToString(CultureInfo.InvariantCulture));
                    break;
            } // switch

            return TdsOperationStatus.Done;
        }

        //
        // Read in a SQLVariant
        //
        // SQLVariant looks like:
        // struct
        // {
        //      BYTE TypeTag
        //      BYTE cbPropBytes
        //      BYTE[] Properties
        //      BYTE[] DataVal
        // }
        internal TdsOperationStatus TryReadSqlVariant(SqlBuffer value, int lenTotal, TdsParserStateObject stateObj)
        {
            // get the SQLVariant type
            byte type;
            TdsOperationStatus result = stateObj.TryReadByte(out type);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            ushort lenMax = 0; // maximum lenData of value inside variant

            // read cbPropBytes
            byte cbPropsActual;
            result = stateObj.TryReadByte(out cbPropsActual);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            MetaType mt = MetaType.GetSqlDataType(type, 0 /*no user datatype*/, 0 /* no lenData, non-nullable type */);
            byte cbPropsExpected = mt.PropBytes;

            int lenConsumed = TdsEnums.SQLVARIANT_SIZE + cbPropsActual; // type, count of propBytes, and actual propBytes
            int lenData = lenTotal - lenConsumed; // length of actual data

            // read known properties and skip unknown properties
            Debug.Assert(cbPropsActual >= cbPropsExpected, "cbPropsActual is less that cbPropsExpected!");

            //
            // now read the value
            //
            switch (type)
            {
                case TdsEnums.SQLBIT:
                case TdsEnums.SQLINT1:
                case TdsEnums.SQLINT2:
                case TdsEnums.SQLINT4:
                case TdsEnums.SQLINT8:
                case TdsEnums.SQLFLT4:
                case TdsEnums.SQLFLT8:
                case TdsEnums.SQLMONEY:
                case TdsEnums.SQLMONEY4:
                case TdsEnums.SQLDATETIME:
                case TdsEnums.SQLDATETIM4:
                case TdsEnums.SQLUNIQUEID:
                    result = TryReadSqlValueInternal(value, type, lenData, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLDECIMALN:
                case TdsEnums.SQLNUMERICN:
                    {
                        Debug.Assert(cbPropsExpected == 2, "SqlVariant: invalid PropBytes for decimal/numeric type!");

                        byte precision;
                        result = stateObj.TryReadByte(out precision);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        byte scale;
                        result = stateObj.TryReadByte(out scale);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        // skip over unknown properties
                        if (cbPropsActual > cbPropsExpected)
                        {
                            result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        result = TryReadSqlDecimal(value, TdsEnums.MAX_NUMERIC_LEN, precision, scale, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }

                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                    //Debug.Assert(TdsEnums.VARNULL == lenData, "SqlVariant: data length for Binary indicates null?");
                    Debug.Assert(cbPropsExpected == 2, "SqlVariant: invalid PropBytes for binary type!");

                    result = stateObj.TryReadUInt16(out lenMax);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    Debug.Assert(lenMax != TdsEnums.SQL_USHORTVARMAXLEN, "bigvarbinary(max) in a sqlvariant");

                    // skip over unknown properties
                    if (cbPropsActual > cbPropsExpected)
                    {
                        result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }

                    goto case TdsEnums.SQLBIT;

                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                    {
                        Debug.Assert(cbPropsExpected == 7, "SqlVariant: invalid PropBytes for character type!");

                        SqlCollation collation;
                        result = TryProcessCollation(stateObj, out collation);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        result = stateObj.TryReadUInt16(out lenMax);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        Debug.Assert(lenMax != TdsEnums.SQL_USHORTVARMAXLEN, "bigvarchar(max) or nvarchar(max) in a sqlvariant");

                        // skip over unknown properties
                        if (cbPropsActual > cbPropsExpected)
                        {
                            result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        Encoding encoding = Encoding.GetEncoding(GetCodePage(collation, stateObj));
                        result = TryReadSqlStringValue(value, type, lenData, encoding, false, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }
                case TdsEnums.SQLDATE:
                    result = TryReadSqlDateTime(value, type, lenData, 0, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLTIME:
                case TdsEnums.SQLDATETIME2:
                case TdsEnums.SQLDATETIMEOFFSET:
                    {
                        Debug.Assert(cbPropsExpected == 1, "SqlVariant: invalid PropBytes for time/datetime2/datetimeoffset type!");

                        byte scale;
                        result = stateObj.TryReadByte(out scale);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        // skip over unknown properties
                        if (cbPropsActual > cbPropsExpected)
                        {
                            result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        result = TryReadSqlDateTime(value, type, lenData, scale, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }

                default:
                    Debug.Fail("Unknown tds type in SqlVariant!" + type.ToString(CultureInfo.InvariantCulture));
                    break;
            } // switch

            return TdsOperationStatus.Done;
        }

        //
        // Translates a com+ object -> SqlVariant
        // when the type is ambiguous, we always convert to the bigger type
        // note that we also write out the maxlen and actuallen members (4 bytes each)
        // in addition to the SQLVariant structure
        //
        internal Task WriteSqlVariantValue(object value, int length, int offset, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            // handle null values
            if (ADP.IsNull(value))
            {
                WriteInt(TdsEnums.FIXEDNULL, stateObj); //maxlen
                WriteInt(TdsEnums.FIXEDNULL, stateObj); //actuallen
                return null;
            }

            MetaType mt = MetaType.GetMetaTypeFromValue(value);

            // Special case data type correction for SqlMoney inside a SqlVariant.
            if ((TdsEnums.SQLNUMERICN == mt.TDSType) && (8 == length))
            {
                // The caller will coerce all SqlTypes to native CLR types, which means SqlMoney will
                // coerce to decimal/SQLNUMERICN (via SqlMoney.Value call).  In the case where the original
                // value was SqlMoney the caller will also pass in the metadata length for the SqlMoney type
                // which is 8 bytes.  To honor the intent of the caller here we coerce this special case
                // input back to SqlMoney from decimal/SQLNUMERICN.
                mt = MetaType.GetMetaTypeFromValue(new SqlMoney((decimal)value));
            }

            if (mt.IsAnsiType)
            {
                length = GetEncodingCharLength((string)value, length, 0, _defaultEncoding);
            }

            // max and actual len are equal to
            // SQLVARIANTSIZE {type (1 byte) + cbPropBytes (1 byte)} + cbPropBytes + length (actual length of data in bytes)
            WriteInt(TdsEnums.SQLVARIANT_SIZE + mt.PropBytes + length, stateObj); // maxLen
            WriteInt(TdsEnums.SQLVARIANT_SIZE + mt.PropBytes + length, stateObj); // actualLen

            // write the SQLVariant header (type and cbPropBytes)
            stateObj.WriteByte(mt.TDSType);
            stateObj.WriteByte(mt.PropBytes);

            // now write the actual PropBytes and data
            switch (mt.TDSType)
            {
                case TdsEnums.SQLFLT4:
                    WriteFloat((float)value, stateObj);
                    break;

                case TdsEnums.SQLFLT8:
                    WriteDouble((double)value, stateObj);
                    break;

                case TdsEnums.SQLINT8:
                    WriteLong((long)value, stateObj);
                    break;

                case TdsEnums.SQLINT4:
                    WriteInt((int)value, stateObj);
                    break;

                case TdsEnums.SQLINT2:
                    WriteShort((short)value, stateObj);
                    break;

                case TdsEnums.SQLINT1:
                    stateObj.WriteByte((byte)value);
                    break;

                case TdsEnums.SQLBIT:
                    if ((bool)value == true)
                    {
                        stateObj.WriteByte(1);
                    }
                    else
                    {
                        stateObj.WriteByte(0);
                    }

                    break;

                case TdsEnums.SQLBIGVARBINARY:
                    {
                        WriteShort(length, stateObj); // propbytes: varlen
                        return WriteBinary(value, length, offset, stateObj, canAccumulate);
                    }

                case TdsEnums.SQLBIGVARCHAR:
                    {
                        string s = (string)value;

                        WriteUnsignedInt(_defaultCollation._info, stateObj); // propbytes: collation.Info
                        stateObj.WriteByte(_defaultCollation._sortId); // propbytes: collation.SortId
                        WriteShort(length, stateObj); // propbyte: varlen
                        return WriteEncodingChar(s, _defaultEncoding, stateObj, canAccumulate);
                    }

                case TdsEnums.SQLUNIQUEID:
                    {
                        Debug.Assert(length == 16, "Invalid length for guid type in com+ object");
                        WriteGuid((Guid)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLNVARCHAR:
                    {
                        string s = (string)value;

                        WriteUnsignedInt(_defaultCollation._info, stateObj); // propbytes: collation.Info
                        stateObj.WriteByte(_defaultCollation._sortId); // propbytes: collation.SortId
                        WriteShort(length, stateObj); // propbyte: varlen

                        // string takes cchar, not cbyte so convert
                        length >>= 1;
                        return WriteString(s, length, offset, stateObj, canAccumulate);
                    }

                case TdsEnums.SQLDATETIME:
                    {
                        TdsDateTime dt = MetaType.FromDateTime((DateTime)value, 8);

                        WriteInt(dt.days, stateObj);
                        WriteInt(dt.time, stateObj);
                        break;
                    }

                case TdsEnums.SQLMONEY:
                    {
                        WriteCurrency((decimal)value, 8, stateObj);
                        break;
                    }

                case TdsEnums.SQLNUMERICN:
                    {
#if NET
                        Span<int> decimalBits = stackalloc int[4];
                        decimal.GetBits((decimal)value, decimalBits);
#else
                        int[] decimalBits = decimal.GetBits((decimal)value);
#endif

                        stateObj.WriteByte(mt.Precision); //propbytes: precision
                        stateObj.WriteByte((byte)((decimalBits[3] & 0x00ff0000) >> 0x10)); // propbytes: scale
                        WriteDecimal((decimal)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLTIME:
                    stateObj.WriteByte(mt.Scale); //propbytes: scale
#if NET
                    if (value is TimeOnly timeOnly)
                    {
                        WriteTime(timeOnly.ToTimeSpan(), mt.Scale, length, stateObj);
                    }
                    else
#endif
                    {
                        WriteTime((TimeSpan)value, mt.Scale, length, stateObj);
                    }
                    break;

                case TdsEnums.SQLDATETIMEOFFSET:
                    stateObj.WriteByte(mt.Scale); //propbytes: scale
                    WriteDateTimeOffset((DateTimeOffset)value, mt.Scale, length, stateObj);
                    break;

                #if NET
                case TdsEnums.SQLDATE:
                    WriteDate((DateOnly)value, stateObj);
                    break;
                #endif

                default:
                    Debug.Fail("unknown tds type for sqlvariant!");
                    break;
            } // switch
            // return point for accumulated writes, note: non-accumulated writes returned from their case statements
            return null;
        }

        // todo: since we now know the difference between SqlWriteVariantValue and SqlWriteRowDataVariant we should consider
        // combining these tow methods.

        //
        // Translates a com+ object -> SqlVariant
        // when the type is ambiguous, we always convert to the bigger type
        // note that we also write out the maxlen and actuallen members (4 bytes each)
        // in addition to the SQLVariant structure
        //
        // Devnote: DataRows are preceded by Metadata. The Metadata includes the MaxLen value.
        // Therefore the sql_variant value must not include the MaxLength. This is the major difference
        // between this method and WriteSqlVariantValue above.
        //
        internal Task WriteSqlVariantDataRowValue(object value, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            // handle null values
            if (ADP.IsNull(value))
            {
                WriteInt(TdsEnums.FIXEDNULL, stateObj);
                return null;
            }

            MetaType metatype = MetaType.GetMetaTypeFromValue(value);
            int length = 0;

            if (metatype.IsAnsiType)
            {
                length = GetEncodingCharLength((string)value, length, 0, _defaultEncoding);
            }

            switch (metatype.TDSType)
            {
                case TdsEnums.SQLFLT4:
                    WriteSqlVariantHeader(6, metatype.TDSType, metatype.PropBytes, stateObj);
                    WriteFloat((float)value, stateObj);
                    break;

                case TdsEnums.SQLFLT8:
                    WriteSqlVariantHeader(10, metatype.TDSType, metatype.PropBytes, stateObj);
                    WriteDouble((double)value, stateObj);
                    break;

                case TdsEnums.SQLINT8:
                    WriteSqlVariantHeader(10, metatype.TDSType, metatype.PropBytes, stateObj);
                    WriteLong((long)value, stateObj);
                    break;

                case TdsEnums.SQLINT4:
                    WriteSqlVariantHeader(6, metatype.TDSType, metatype.PropBytes, stateObj);
                    WriteInt((int)value, stateObj);
                    break;

                case TdsEnums.SQLINT2:
                    WriteSqlVariantHeader(4, metatype.TDSType, metatype.PropBytes, stateObj);
                    WriteShort((short)value, stateObj);
                    break;

                case TdsEnums.SQLINT1:
                    WriteSqlVariantHeader(3, metatype.TDSType, metatype.PropBytes, stateObj);
                    stateObj.WriteByte((byte)value);
                    break;

                case TdsEnums.SQLBIT:
                    WriteSqlVariantHeader(3, metatype.TDSType, metatype.PropBytes, stateObj);
                    if ((bool)value == true)
                    {
                        stateObj.WriteByte(1);
                    }
                    else
                    {
                        stateObj.WriteByte(0);
                    }

                    break;

                case TdsEnums.SQLBIGVARBINARY:
                    {
                        length = GetBinaryLength(value);
                        WriteSqlVariantHeader(4 + length, metatype.TDSType, metatype.PropBytes, stateObj);
                        WriteShort(length, stateObj); // propbytes: varlen
                        return WriteBinary(value, length, 0, stateObj, canAccumulate);
                    }

                case TdsEnums.SQLBIGVARCHAR:
                    {
                        string s = (string)value;

                        length = s.Length;
                        WriteSqlVariantHeader(9 + length, metatype.TDSType, metatype.PropBytes, stateObj);
                        WriteUnsignedInt(_defaultCollation._info, stateObj); // propbytes: collation.Info
                        stateObj.WriteByte(_defaultCollation._sortId); // propbytes: collation.SortId
                        WriteShort(length, stateObj);
                        return WriteEncodingChar(s, _defaultEncoding, stateObj, canAccumulate);
                    }

                case TdsEnums.SQLUNIQUEID:
                    {
                        WriteSqlVariantHeader(18, metatype.TDSType, metatype.PropBytes, stateObj);
                        WriteGuid((Guid)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLNVARCHAR:
                    {
                        string s = (string)value;

                        length = s.Length * 2;
                        WriteSqlVariantHeader(9 + length, metatype.TDSType, metatype.PropBytes, stateObj);
                        WriteUnsignedInt(_defaultCollation._info, stateObj); // propbytes: collation.Info
                        stateObj.WriteByte(_defaultCollation._sortId); // propbytes: collation.SortId
                        WriteShort(length, stateObj); // propbyte: varlen

                        // string takes cchar, not cbyte so convert
                        length >>= 1;
                        return WriteString(s, length, 0, stateObj, canAccumulate);
                    }

                case TdsEnums.SQLDATETIME:
                    {
                        TdsDateTime dt = MetaType.FromDateTime((DateTime)value, 8);

                        WriteSqlVariantHeader(10, metatype.TDSType, metatype.PropBytes, stateObj);
                        WriteInt(dt.days, stateObj);
                        WriteInt(dt.time, stateObj);
                        break;
                    }

                case TdsEnums.SQLMONEY:
                    {
                        WriteSqlVariantMoney((SqlMoney)value, stateObj, isSmallMoney: false);
                        break;
                    }

                case TdsEnums.SQLNUMERICN:
                    {
#if NET
                        Span<int> decimalBits = stackalloc int[4];
                        decimal.GetBits((decimal)value, decimalBits);
#else
                        int[] decimalBits = decimal.GetBits((decimal)value);
#endif
                        WriteSqlVariantHeader(21, metatype.TDSType, metatype.PropBytes, stateObj);
                        stateObj.WriteByte(metatype.Precision); //propbytes: precision
                        stateObj.WriteByte((byte)((decimalBits[3] & 0x00ff0000) >> 0x10)); // propbytes: scale
                        WriteDecimal((decimal)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLTIME:
                    WriteSqlVariantHeader(8, metatype.TDSType, metatype.PropBytes, stateObj);
                    stateObj.WriteByte(metatype.Scale); //propbytes: scale
#if NET
                    if (value is TimeOnly timeOnly)
                    {
                        WriteTime(timeOnly.ToTimeSpan(), metatype.Scale, 5, stateObj);
                    }
                    else
#endif
                    {
                        WriteTime((TimeSpan)value, metatype.Scale, 5, stateObj);
                    }
                    break;

                case TdsEnums.SQLDATETIMEOFFSET:
                    WriteSqlVariantHeader(13, metatype.TDSType, metatype.PropBytes, stateObj);
                    stateObj.WriteByte(metatype.Scale); //propbytes: scale
                    WriteDateTimeOffset((DateTimeOffset)value, metatype.Scale, 10, stateObj);
                    break;

                #if NET
                case TdsEnums.SQLDATE:
                    WriteSqlVariantHeader(5, metatype.TDSType, metatype.PropBytes, stateObj);
                    WriteDate((DateOnly)value, stateObj);
                    break;
                #endif

                default:
                    Debug.Fail("unknown tds type for sqlvariant!");
                    break;
            } // switch
            // return point for accumulated writes, note: non-accumulated writes returned from their case statements
            return null;
        }

        internal void WriteSqlVariantHeader(int length, byte tdstype, byte propbytes, TdsParserStateObject stateObj)
        {
            WriteInt(length, stateObj);
            stateObj.WriteByte(tdstype);
            stateObj.WriteByte(propbytes);
        }

        internal void WriteSqlVariantMoney(SqlMoney value, TdsParserStateObject stateObj, bool isSmallMoney)
        {
            int length = isSmallMoney ? 4 : 8;
            byte type = (byte)(isSmallMoney ? TdsEnums.SQLMONEY4 : TdsEnums.SQLMONEY);
            WriteSqlVariantHeader(length + 2, type, 0, stateObj);
            WriteSqlMoney(value, length, stateObj);
        }

        internal void WriteSqlVariantDateTime2(DateTime value, TdsParserStateObject stateObj)
        {
            SmiMetaData dateTime2MetaData = SmiMetaData.DefaultDateTime2;
            // NOTE: 3 bytes added here to support additional header information for variant - internal type, scale prop, scale
            WriteSqlVariantHeader((int)(dateTime2MetaData.MaxLength + 3), TdsEnums.SQLDATETIME2, 1 /* one scale prop */, stateObj);
            stateObj.WriteByte(dateTime2MetaData.Scale); //scale property
            WriteDateTime2(value, dateTime2MetaData.Scale, (int)(dateTime2MetaData.MaxLength), stateObj);
        }

        internal void WriteSqlVariantDate(DateTime value, TdsParserStateObject stateObj)
        {
            SmiMetaData dateMetaData = SmiMetaData.DefaultDate;
            // NOTE: 2 bytes added here to support additional header information for variant - internal type, scale prop (ignoring scale here)
            WriteSqlVariantHeader((int)(dateMetaData.MaxLength + 2), TdsEnums.SQLDATE, 0 /* one scale prop */, stateObj);
            WriteDate(value, stateObj);
        }

        private byte[] SerializeSqlMoney(SqlMoney value, int length, TdsParserStateObject stateObj)
        {
            return SerializeCurrency(value.Value, length, stateObj);
        }

        private void WriteSqlMoney(SqlMoney value, int length, TdsParserStateObject stateObj)
        {
            // UNDONE: can I use SqlMoney.ToInt64()?
#if NET
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(value.Value, bits);
#else
            int[] bits = decimal.GetBits(value.Value);
#endif

            // this decimal should be scaled by 10000 (regardless of what the incoming decimal was scaled by)
            bool isNeg = (0 != (bits[3] & unchecked((int)0x80000000)));
            long l = ((long)(uint)bits[1]) << 0x20 | (uint)bits[0];

            if (isNeg)
            {
                l = -l;
            }

            if (length == 4)
            {
                decimal decimalValue = value.Value;

                // validate the value can be represented as a small money
                if (decimalValue < TdsEnums.SQL_SMALL_MONEY_MIN || decimalValue > TdsEnums.SQL_SMALL_MONEY_MAX)
                {
                    throw SQL.MoneyOverflow(decimalValue.ToString(CultureInfo.InvariantCulture));
                }

                WriteInt((int)l, stateObj);
            }
            else
            {
                WriteInt((int)(l >> 0x20), stateObj);
                WriteInt((int)l, stateObj);
            }
        }

        private byte[] SerializeCurrency(Decimal value, int length, TdsParserStateObject stateObj)
        {
            SqlMoney m = new SqlMoney(value);
#if NET
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(m.Value, bits);
#else
            int[] bits = decimal.GetBits(m.Value);
#endif

            // this decimal should be scaled by 10000 (regardless of what the incoming decimal was scaled by)
            bool isNeg = (0 != (bits[3] & unchecked((int)0x80000000)));
            long l = ((long)(uint)bits[1]) << 0x20 | (uint)bits[0];

            if (isNeg)
            {
                l = -l;
            }

            if (length == 4)
            {
                // validate the value can be represented as a small money
                if (value < TdsEnums.SQL_SMALL_MONEY_MIN || value > TdsEnums.SQL_SMALL_MONEY_MAX)
                {
                    throw SQL.MoneyOverflow(value.ToString(CultureInfo.InvariantCulture));
                }

                // We normalize to allow conversion across data types. SMALLMONEY is serialized into a MONEY.
                length = 8;
            }

            Debug.Assert(8 == length, "invalid length in SerializeCurrency");
            if (stateObj._bLongBytes == null)
            {
                stateObj._bLongBytes = new byte[8];
            }

            byte[] bytes = stateObj._bLongBytes;
            int current = 0;

            byte[] bytesPart = SerializeInt((int)(l >> 0x20), stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;

            bytesPart = SerializeInt((int)l, stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);

            return bytes;
        }

        private void WriteCurrency(decimal value, int length, TdsParserStateObject stateObj)
        {
            SqlMoney m = new SqlMoney(value);
#if NET
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(m.Value, bits);
#else
            int[] bits = decimal.GetBits(m.Value);
#endif

            // this decimal should be scaled by 10000 (regardless of what the incoming decimal was scaled by)
            bool isNeg = (0 != (bits[3] & unchecked((int)0x80000000)));
            long l = ((long)(uint)bits[1]) << 0x20 | (uint)bits[0];

            if (isNeg)
            {
                l = -l;
            }

            if (length == 4)
            {
                // validate the value can be represented as a small money
                if (value < TdsEnums.SQL_SMALL_MONEY_MIN || value > TdsEnums.SQL_SMALL_MONEY_MAX)
                {
                    throw SQL.MoneyOverflow(value.ToString(CultureInfo.InvariantCulture));
                }

                WriteInt((int)l, stateObj);
            }
            else
            {
                WriteInt((int)(l >> 0x20), stateObj);
                WriteInt((int)l, stateObj);
            }
        }

        private byte[] SerializeDate(DateTime value)
        {
            long days = value.Subtract(DateTime.MinValue).Days;
            return SerializePartialLong(days, 3);
        }

        private void WriteDate(DateTime value, TdsParserStateObject stateObj)
        {
            long days = value.Subtract(DateTime.MinValue).Days;
            WritePartialLong(days, 3, stateObj);
        }

#if NET
        private void WriteDate(DateOnly value, TdsParserStateObject stateObj) =>
            WritePartialLong(value.DayNumber, 3, stateObj);
#endif

        private byte[] SerializeTime(TimeSpan value, byte scale, int length)
        {
            if (0 > value.Ticks || value.Ticks >= TimeSpan.TicksPerDay)
            {
                throw SQL.TimeOverflow(value.ToString());
            }

            long time = value.Ticks / TdsEnums.TICKS_FROM_SCALE[scale];

            // We normalize to maximum precision to allow conversion across different precisions.
            time = time * TdsEnums.TICKS_FROM_SCALE[scale];
            length = TdsEnums.MAX_TIME_LENGTH;

            return SerializePartialLong(time, length);
        }

        private void WriteTime(TimeSpan value, byte scale, int length, TdsParserStateObject stateObj)
        {
            if (0 > value.Ticks || value.Ticks >= TimeSpan.TicksPerDay)
            {
                throw SQL.TimeOverflow(value.ToString());
            }
            long time = value.Ticks / TdsEnums.TICKS_FROM_SCALE[scale];
            WritePartialLong(time, length, stateObj);
        }

        private byte[] SerializeDateTime2(DateTime value, byte scale, int length)
        {
            long time = value.TimeOfDay.Ticks / TdsEnums.TICKS_FROM_SCALE[scale]; // DateTime.TimeOfDay always returns a valid TimeSpan for Time

            // We normalize to maximum precision to allow conversion across different precisions.
            time = time * TdsEnums.TICKS_FROM_SCALE[scale];
            length = TdsEnums.MAX_DATETIME2_LENGTH;

            byte[] bytes = new byte[length];
            byte[] bytesPart;
            int current = 0;

            bytesPart = SerializePartialLong(time, length - 3);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, length - 3);
            current += length - 3;

            bytesPart = SerializeDate(value);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 3);

            return bytes;
        }

        private void WriteDateTime2(DateTime value, byte scale, int length, TdsParserStateObject stateObj)
        {
            long time = value.TimeOfDay.Ticks / TdsEnums.TICKS_FROM_SCALE[scale]; // DateTime.TimeOfDay always returns a valid TimeSpan for Time
            WritePartialLong(time, length - 3, stateObj);
            WriteDate(value, stateObj);
        }

        private byte[] SerializeDateTimeOffset(DateTimeOffset value, byte scale, int length)
        {
            byte[] bytesPart;
            int current = 0;

            bytesPart = SerializeDateTime2(value.UtcDateTime, scale, length - 2);

            // We need to allocate the array after we have received the length of the serialized value
            // since it might be higher due to normalization.
            length = bytesPart.Length + 2;
            byte[] bytes = new byte[length];

            Buffer.BlockCopy(bytesPart, 0, bytes, current, length - 2);
            current += length - 2;

            Int16 offset = (Int16)value.Offset.TotalMinutes;
            bytes[current++] = (byte)(offset & 0xff);
            bytes[current++] = (byte)((offset >> 8) & 0xff);

            return bytes;
        }

        private void WriteDateTimeOffset(DateTimeOffset value, byte scale, int length, TdsParserStateObject stateObj)
        {
            WriteDateTime2(value.UtcDateTime, scale, length - 2, stateObj);
            short offset = (short)value.Offset.TotalMinutes;
            stateObj.WriteByte((byte)(offset & 0xff));
            stateObj.WriteByte((byte)((offset >> 8) & 0xff));
        }

        private TdsOperationStatus TryReadSqlDecimal(SqlBuffer value, int length, byte precision, byte scale, TdsParserStateObject stateObj)
        {
            byte byteValue;
            TdsOperationStatus result = stateObj.TryReadByte(out byteValue);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            bool fPositive = (1 == byteValue);

            length = checked((int)length - 1);

            Span<int> bits = stackalloc int[4];
            result = TryReadDecimalBits(length, stateObj, bits);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            value.SetToDecimal(precision, scale, fPositive, bits);
            return TdsOperationStatus.Done;
        }

        // @devnote: length should be size of decimal without the sign
        // @devnote: sign should have already been read off the wire
        private TdsOperationStatus TryReadDecimalBits(int length, TdsParserStateObject stateObj, Span<int> bits)
        {
            Debug.Assert(bits.Length == 4);
            Debug.Assert((length > 0) &&
                         (length <= TdsEnums.MAX_NUMERIC_LEN - 1) &&
                         (length % 4 == 0), "decimal should have 4, 8, 12, or 16 bytes of data");

            int decLength = length >> 2;

            for (int i = 0; i < decLength; i++)
            {
                // up to 16 bytes of data following the sign byte
                TdsOperationStatus result = stateObj.TryReadInt32(out bits[i]);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            return TdsOperationStatus.Done;
        }

        internal static SqlDecimal AdjustSqlDecimalScale(SqlDecimal d, int newScale)
        {
            if (d.Scale != newScale)
            {
                bool round = !LocalAppContextSwitches.TruncateScaledDecimal;
                return SqlDecimal.AdjustScale(d, newScale - d.Scale, round);
            }

            return d;
        }

        internal static SqlDecimal AdjustDecimalScale(decimal value, int newScale)
        {
#if NET
            Span<int> decimalBits = stackalloc int[4];
            decimal.GetBits(value, decimalBits);
#else
            int[] decimalBits = decimal.GetBits(value);
#endif
            int oldScale = (decimalBits[3] & 0x00ff0000) >> 0x10;
            SqlDecimal num = new SqlDecimal(value);

            if (newScale != oldScale)
            {
                bool round = !LocalAppContextSwitches.TruncateScaledDecimal;
                num = SqlDecimal.AdjustScale(num, newScale - oldScale, round);
            }

            return num;
        }

        internal byte[] SerializeSqlDecimal(SqlDecimal d, TdsParserStateObject stateObj)
        {
            if (stateObj._bDecimalBytes == null)
            {
                stateObj._bDecimalBytes = new byte[17];
            }

            byte[] bytes = stateObj._bDecimalBytes;
            int current = 0;

            // sign
            if (d.IsPositive)
            {
                bytes[current++] = 1;
            }
            else
            {
                bytes[current++] = 0;
            }

            Span<uint> data = stackalloc uint[4];
#if NET
            d.WriteTdsValue(data);
#else
            SqlTypeWorkarounds.SqlDecimalWriteTdsValue(d, data);
#endif

            byte[] bytesPart = SerializeUnsignedInt(data[0], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeUnsignedInt(data[1], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeUnsignedInt(data[2], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeUnsignedInt(data[3], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);

            return bytes;
        }

        internal void WriteSqlDecimal(SqlDecimal d, TdsParserStateObject stateObj)
        {
            // sign
            if (d.IsPositive)
            {
                stateObj.WriteByte(1);
            }
            else
            {
                stateObj.WriteByte(0);
            }

            Span<uint> data = stackalloc uint[4];
#if NET
            d.WriteTdsValue(data);
#else
            SqlTypeWorkarounds.SqlDecimalWriteTdsValue(d, data);
#endif

            WriteUnsignedInt(data[0], stateObj);
            WriteUnsignedInt(data[1], stateObj);
            WriteUnsignedInt(data[2], stateObj);
            WriteUnsignedInt(data[3], stateObj);
        }

        private byte[] SerializeDecimal(decimal value, TdsParserStateObject stateObj)
        {
#if NET
            Span<int> decimalBits = stackalloc int[4];
            decimal.GetBits(value, decimalBits);
#else
            int[] decimalBits = decimal.GetBits(value);
#endif
            if (stateObj._bDecimalBytes == null)
            {
                stateObj._bDecimalBytes = new byte[17];
            }

            byte[] bytes = stateObj._bDecimalBytes;
            int current = 0;

            /*
             Returns a binary representation of a Decimal. The return value is an integer
             array with four elements. Elements 0, 1, and 2 contain the low, middle, and
             high 32 bits of the 96-bit integer part of the Decimal. Element 3 contains
             the scale factor and sign of the Decimal: bits 0-15 (the lower word) are
             unused; bits 16-23 contain a value between 0 and 28, indicating the power of
             10 to divide the 96-bit integer part by to produce the Decimal value; bits 24-
             30 are unused; and finally bit 31 indicates the sign of the Decimal value, 0
             meaning positive and 1 meaning negative.

             SQLDECIMAL/SQLNUMERIC has a byte stream of:
             struct {
                 BYTE sign; // 1 if positive, 0 if negative
                 BYTE data[];
             }

             For TDS 7.0 and above, there are always 17 bytes of data
            */

            // write the sign (note that COM and SQL are opposite)
            if (0x80000000 == (decimalBits[3] & 0x80000000))
            {
                bytes[current++] = 0;
            }
            else
            {
                bytes[current++] = 1;
            }

            byte[] bytesPart = SerializeInt(decimalBits[0], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeInt(decimalBits[1], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeInt(decimalBits[2], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeInt(0, stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);

            return bytes;
        }

        private void WriteDecimal(decimal value, TdsParserStateObject stateObj)
        {
#if NET
            Span<int> decimalBits = stackalloc int[4];
            decimal.GetBits(value, decimalBits);
#else
            int[] decimalBits = decimal.GetBits(value);
#endif

            /*
             Returns a binary representation of a Decimal. The return value is an integer
             array with four elements. Elements 0, 1, and 2 contain the low, middle, and
             high 32 bits of the 96-bit integer part of the Decimal. Element 3 contains
             the scale factor and sign of the Decimal: bits 0-15 (the lower word) are
             unused; bits 16-23 contain a value between 0 and 28, indicating the power of
             10 to divide the 96-bit integer part by to produce the Decimal value; bits 24-
             30 are unused; and finally bit 31 indicates the sign of the Decimal value, 0
             meaning positive and 1 meaning negative.

             SQLDECIMAL/SQLNUMERIC has a byte stream of:
             struct {
                 BYTE sign; // 1 if positive, 0 if negative
                 BYTE data[];
             }

             For TDS 7.0 and above, there are always 17 bytes of data
            */

            // write the sign (note that COM and SQL are opposite)
            if ((decimalBits[3] & 0x80000000) == 0x80000000)
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte(1);
            }

            WriteInt(decimalBits[0], stateObj);
            WriteInt(decimalBits[1], stateObj);
            WriteInt(decimalBits[2], stateObj);
            WriteInt(0, stateObj);
        }

        private void WriteIdentifier(string s, TdsParserStateObject stateObj)
        {
            if (s != null)
            {
                stateObj.WriteByte(checked((byte)s.Length));
                WriteString(s, stateObj);
            }
            else
            {
                stateObj.WriteByte((byte)0);
            }
        }

        private void WriteIdentifierWithShortLength(string s, TdsParserStateObject stateObj)
        {
            if (s != null)
            {
                WriteShort(checked((short)s.Length), stateObj);
                WriteString(s, stateObj);
            }
            else
            {
                WriteShort(0, stateObj);
            }
        }

        private Task WriteString(string s, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            return WriteString(s, s.Length, 0, stateObj, canAccumulate);
        }

        internal byte[] SerializeCharArray(char[] carr, int length, int offset)
        {
            int cBytes = ADP.CharSize * length;
            byte[] bytes = new byte[cBytes];

            CopyCharsToBytes(carr, offset, bytes, 0, length);
            return bytes;
        }

        internal Task WriteCharArray(char[] carr, int length, int offset, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            int cBytes = ADP.CharSize * length;

            // Perf shortcut: If it fits, write directly to the outBuff
            if (cBytes < (stateObj._outBuff.Length - stateObj._outBytesUsed))
            {
                CopyCharsToBytes(carr, offset, stateObj._outBuff, stateObj._outBytesUsed, length);
                stateObj._outBytesUsed += cBytes;
                return null;
            }
            else
            {
                if (stateObj._bTmp == null || stateObj._bTmp.Length < cBytes)
                {
                    stateObj._bTmp = new byte[cBytes];
                }

                CopyCharsToBytes(carr, offset, stateObj._bTmp, 0, length);
                return stateObj.WriteByteArray(stateObj._bTmp, cBytes, 0, canAccumulate);
            }
        }

        internal byte[] SerializeString(string s, int length, int offset)
        {
            int cBytes = ADP.CharSize * length;
            byte[] bytes = new byte[cBytes];

            CopyStringToBytes(s, offset, bytes, 0, length);
            return bytes;
        }

        internal Task WriteString(string s, int length, int offset, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            int cBytes = ADP.CharSize * length;

            // Perf shortcut: If it fits, write directly to the outBuff
            if (cBytes < (stateObj._outBuff.Length - stateObj._outBytesUsed))
            {
                CopyStringToBytes(s, offset, stateObj._outBuff, stateObj._outBytesUsed, length);
                stateObj._outBytesUsed += cBytes;
                return null;
            }
            else
            {
                if (stateObj._bTmp == null || stateObj._bTmp.Length < cBytes)
                {
                    stateObj._bTmp = new byte[cBytes];
                }

                CopyStringToBytes(s, offset, stateObj._bTmp, 0, length);
                return stateObj.WriteByteArray(stateObj._bTmp, cBytes, 0, canAccumulate);
            }
        }


        private static void CopyCharsToBytes(char[] source, int sourceOffset, byte[] dest, int destOffset, int charLength)
        {
            if (!BitConverter.IsLittleEndian)
            {
                int desti = 0;
                Span<byte> span = dest.AsSpan();
                for (int srci = 0; srci < charLength; srci++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(desti + destOffset), (ushort)source[srci + sourceOffset]);
                    desti += 2;
                }
            }
            else
            {
                Buffer.BlockCopy(source, sourceOffset, dest, destOffset, charLength * ADP.CharSize);
            }
        }

        private static void CopyStringToBytes(string source, int sourceOffset, byte[] dest, int destOffset, int charLength)
        {
            Encoding.Unicode.GetBytes(source, sourceOffset, charLength, dest, destOffset);
        }

        private Task WriteEncodingChar(string s, Encoding encoding, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            return WriteEncodingChar(s, s.Length, 0, encoding, stateObj, canAccumulate);
        }

        private byte[] SerializeEncodingChar(string s, int numChars, int offset, Encoding encoding)
        {
            // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
            // 7.0 has no support for multiple code pages in data - single code page support only
            encoding ??= _defaultEncoding;

            return encoding.GetBytes(s, offset, numChars);
        }

        private Task WriteEncodingChar(string s, int numChars, int offset, Encoding encoding, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
            // 7.0 has no support for multiple code pages in data - single code page support only
            encoding ??= _defaultEncoding;

            // Optimization: if the entire string fits in the current buffer, then copy it directly
            int bytesLeft = stateObj._outBuff.Length - stateObj._outBytesUsed;
            if ((numChars <= bytesLeft) && (encoding.GetMaxByteCount(numChars) <= bytesLeft))
            {
                int bytesWritten = encoding.GetBytes(s, offset, numChars, stateObj._outBuff, stateObj._outBytesUsed);
                stateObj._outBytesUsed += bytesWritten;
                return null;
            }
            else
            {
                byte[] byteData = encoding.GetBytes(s, offset, numChars);
                Debug.Assert(byteData != null, "no data from encoding");
                return stateObj.WriteByteArray(byteData, byteData.Length, 0, canAccumulate);
            }
        }

        internal int GetEncodingCharLength(string value, int numChars, int charOffset, Encoding encoding)
        {
            if (string.IsNullOrEmpty(value))
            {
                return 0;
            }

            // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
            // 7.0 has no support for multiple code pages in data - single code page support only
            if (encoding == null)
            {
                if (_defaultEncoding == null)
                {
                    ThrowUnsupportedCollationEncountered(null);
                }

                encoding = _defaultEncoding;
            }

            return encoding.GetByteCount(value, charOffset, numChars);
        }

        //
        // Returns the data stream length of the data identified by tds type or SqlMetaData returns
        // Returns either the total size or the size of the first chunk for partially length prefixed types.
        //
        internal TdsOperationStatus TryGetDataLength(TdsTypeInfo colmeta, TdsParserStateObject stateObj, out ulong length)
        {
            // Read the total length for partially length-prefixed values.
            if (colmeta.MetaType.IsPlp)
            {
                Debug.Assert(colmeta.TdsType == TdsEnums.SQLXMLTYPE ||
                             colmeta.TdsType == TdsEnums.SQLBIGVARCHAR ||
                             colmeta.TdsType == TdsEnums.SQLBIGVARBINARY ||
                             colmeta.TdsType == TdsEnums.SQLNVARCHAR ||
                             colmeta.TdsType == TdsEnums.SQLJSON ||
                             // Large UDTs is WinFS-only
                             colmeta.TdsType == TdsEnums.SQLUDT,
                             "GetDataLength:Invalid streaming datatype");
                return stateObj.TryReadPlpLength(true, out length);
            }
            else
            {
                int intLength;
                TdsOperationStatus result = TryGetTokenLength(colmeta.TdsType, stateObj, out intLength);
                if (result != TdsOperationStatus.Done)
                {
                    length = 0;
                    return result;
                }
                if (intLength < 0)
                {
                    // Length is encoded as an unsigned 32-bit value but consumed through signed
                    // allocation APIs. Reject the upper half here so the maximum accepted value
                    // remains int.MaxValue rather than wrapping into a small or negative length.
                    throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, intLength);
                }
                length = (ulong)intLength;
                return TdsOperationStatus.Done;
            }
        }

        //
        // returns the token length of the token or tds type
        // Returns -1 for partially length prefixed (plp) types for metadata info.
        // DOES NOT handle plp data streams correctly!!!
        // Plp data streams length information should be obtained from GetDataLength
        //
        internal TdsOperationStatus TryGetTokenLength(byte token, TdsParserStateObject stateObj, out int tokenLength)
        {
            Debug.Assert(token != 0, "0 length token!");
            TdsOperationStatus result;

            switch (token)
            { // rules about SQLLenMask no longer apply to new tokens (as of 7.4)
                case TdsEnums.SQLFEATUREEXTACK:
                    tokenLength = -1;
                    return TdsOperationStatus.Done;
                case TdsEnums.SQLSESSIONSTATE:
                case TdsEnums.SQLFEDAUTHINFO:
                    return stateObj.TryReadInt32(out tokenLength);
            }

            if (token == TdsEnums.SQLUDT)
            { // special case for UDTs
                tokenLength = -1; // Should we return -1 or not call GetTokenLength for UDTs?
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLRETURNVALUE)
            {
                tokenLength = -1; // RETURNVALUE has no token length field.
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLXMLTYPE)
            {
                ushort value;
                result = stateObj.TryReadUInt16(out value);
                if (result != TdsOperationStatus.Done)
                {
                    tokenLength = 0;
                    return result;
                }
                tokenLength = (int)value;
                Debug.Assert(tokenLength == TdsEnums.SQL_USHORTVARMAXLEN, "Invalid token stream for xml datatype");
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLJSON)
            {
                tokenLength = -1;
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLVECTOR)
            {
                ushort value;
                result = stateObj.TryReadUInt16(out value);
                if (result != TdsOperationStatus.Done)
                {
                    tokenLength = 0;
                    return result;
                }
                tokenLength = value;
                return TdsOperationStatus.Done;
            }

            switch (token & TdsEnums.SQLLenMask)
            {
                case TdsEnums.SQLFixedLen:
                    tokenLength = ((0x01 << ((token & 0x0c) >> 2))) & 0xff;
                    return TdsOperationStatus.Done;
                case TdsEnums.SQLZeroLen:
                    tokenLength = 0;
                    return TdsOperationStatus.Done;
                case TdsEnums.SQLVarLen:
                case TdsEnums.SQLVarCnt:
                    if (0 != (token & 0x80))
                    {
                        if (stateObj.IsSnapshotContinuing())
                        {
                            tokenLength = stateObj.GetSnapshotStorageLength<byte>();
                            Debug.Assert(tokenLength != 0, "stored buffer length on continue must contain the length of the data required for the token");
                        }
                        else
                        {
                            ushort value;
                            result = stateObj.TryReadUInt16(out value);
                            if (result != TdsOperationStatus.Done)
                            {
                                tokenLength = 0;
                                return result;
                            }
                            tokenLength = value;
                        }
                        return TdsOperationStatus.Done;
                    }
                    else if (0 == (token & 0x0c))
                    {
                        // UNDONE: This should be uint
                        return stateObj.TryReadInt32(out tokenLength);
                    }
                    else
                    {
                        byte value;
                        result = stateObj.TryReadByte(out value);
                        if (result != TdsOperationStatus.Done)
                        {
                            tokenLength = 0;
                            return result;
                        }
                        tokenLength = value;
                        return TdsOperationStatus.Done;
                    }
                default:
                    Debug.Fail("Unknown token length!");
                    tokenLength = 0;
                    return TdsOperationStatus.Done;
            }
        }

        private void ProcessAttention(TdsParserStateObject stateObj)
        {
            if (_state == TdsParserState.Closed || _state == TdsParserState.Broken)
            {
                return;
            }
            Debug.Assert(stateObj._attentionSent, "invalid attempt to ProcessAttention, attentionSent == false!");

            // Attention processing scenarios:
            // 1) EOM packet with header ST_AACK bit plus DONE with status DONE_ATTN
            // 2) Packet without ST_AACK header bit but has DONE with status DONE_ATTN
            // 3) Secondary timeout occurs while reading, break connection

            // Since errors can occur and we need to cancel prior to throwing those errors, we
            // cache away error state and then process TDS for the attention.  We restore those
            // errors after processing.
            stateObj.StoreErrorAndWarningForAttention();

            try
            {
                // Call run loop to process looking for attention ack.
                Run(RunBehavior.Attention, null, null, null, stateObj);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                // If an exception occurs - break the connection.
                // Attention error will not be thrown in this case by Run(), but other failures may.
                ADP.TraceExceptionWithoutRethrow(e);
                _state = TdsParserState.Broken;
                _connHandler.BreakConnection();

                throw;
            }

            stateObj.RestoreErrorAndWarningAfterAttention();

            Debug.Assert(!stateObj._attentionSent, "Invalid attentionSent state at end of ProcessAttention");
        }

        private static int StateValueLength(int dataLen)
        {
            return dataLen < 0xFF ? (dataLen + 1) : (dataLen + 5);
        }

        internal int WriteSessionRecoveryFeatureRequest(SessionData reconnectData, bool write /* if false just calculates the length */)
        {
            int len = 1;
            if (write)
            {
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_SRECOVERY);
            }
            if (reconnectData == null)
            {
                if (write)
                {
                    WriteInt(0, _physicalStateObj);
                }
                len += 4;
            }
            else
            {
                Debug.Assert(reconnectData._unrecoverableStatesCount == 0, "Unrecoverable state count should be 0");
                int initialLength = 0; // sizeof(DWORD) - length itself
                initialLength += 1 + 2 * TdsParserStaticMethods.NullAwareStringLength(reconnectData._initialDatabase);
                initialLength += 1 + 2 * TdsParserStaticMethods.NullAwareStringLength(reconnectData._initialLanguage);
                initialLength += (reconnectData._initialCollation == null) ? 1 : 6;
                for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                {
                    if (reconnectData._initialState[i] != null)
                    {
                        initialLength += 1 /* StateId*/ + StateValueLength(reconnectData._initialState[i].Length);
                    }
                }
                int currentLength = 0; // sizeof(DWORD) - length itself
                currentLength += 1 + 2 * (reconnectData._initialDatabase == reconnectData._database ? 0 : TdsParserStaticMethods.NullAwareStringLength(reconnectData._database));
                currentLength += 1 + 2 * (reconnectData._initialLanguage == reconnectData._language ? 0 : TdsParserStaticMethods.NullAwareStringLength(reconnectData._language));
                currentLength += (reconnectData._collation != null && !SqlCollation.Equals(reconnectData._collation, reconnectData._initialCollation)) ? 6 : 1;
                bool[] writeState = new bool[SessionData._maxNumberOfSessionStates];
                for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                {
                    if (reconnectData._delta[i] != null)
                    {
                        Debug.Assert(reconnectData._delta[i]._recoverable, "State should be recoverable");
                        writeState[i] = true;
                        if (reconnectData._initialState[i] != null && reconnectData._initialState[i].Length == reconnectData._delta[i]._dataLength)
                        {
                            writeState[i] = false;
                            for (int j = 0; j < reconnectData._delta[i]._dataLength; j++)
                            {
                                if (reconnectData._initialState[i][j] != reconnectData._delta[i]._data[j])
                                {
                                    writeState[i] = true;
                                    break;
                                }
                            }
                        }
                        if (writeState[i])
                        {
                            currentLength += 1 /* StateId*/ + StateValueLength(reconnectData._delta[i]._dataLength);
                        }
                    }
                }
                if (write)
                {
                    WriteInt(8 + initialLength + currentLength, _physicalStateObj); // length of data w/o total length (initial + current + 2 * sizeof(DWORD))
                    WriteInt(initialLength, _physicalStateObj);
                    WriteIdentifier(reconnectData._initialDatabase, _physicalStateObj);
                    WriteCollation(reconnectData._initialCollation, _physicalStateObj);
                    WriteIdentifier(reconnectData._initialLanguage, _physicalStateObj);
                    for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                    {
                        if (reconnectData._initialState[i] != null)
                        {
                            _physicalStateObj.WriteByte((byte)i);
                            if (reconnectData._initialState[i].Length < 0xFF)
                            {
                                _physicalStateObj.WriteByte((byte)reconnectData._initialState[i].Length);
                            }
                            else
                            {
                                _physicalStateObj.WriteByte(0xFF);
                                WriteInt(reconnectData._initialState[i].Length, _physicalStateObj);
                            }
                            _physicalStateObj.WriteByteArray(reconnectData._initialState[i], reconnectData._initialState[i].Length, 0);
                        }
                    }
                    WriteInt(currentLength, _physicalStateObj);
                    WriteIdentifier(reconnectData._database != reconnectData._initialDatabase ? reconnectData._database : null, _physicalStateObj);
                    WriteCollation(SqlCollation.Equals(reconnectData._initialCollation, reconnectData._collation) ? null : reconnectData._collation, _physicalStateObj);
                    WriteIdentifier(reconnectData._language != reconnectData._initialLanguage ? reconnectData._language : null, _physicalStateObj);
                    for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                    {
                        if (writeState[i])
                        {
                            _physicalStateObj.WriteByte((byte)i);
                            if (reconnectData._delta[i]._dataLength < 0xFF)
                            {
                                _physicalStateObj.WriteByte((byte)reconnectData._delta[i]._dataLength);
                            }
                            else
                            {
                                _physicalStateObj.WriteByte(0xFF);
                                WriteInt(reconnectData._delta[i]._dataLength, _physicalStateObj);
                            }
                            _physicalStateObj.WriteByteArray(reconnectData._delta[i]._data, reconnectData._delta[i]._dataLength, 0);
                        }
                    }
                }
                len += initialLength + currentLength + 12 /* length fields (initial, current, total) */;
            }
            return len;
        }

        internal int WriteFedAuthFeatureRequest(FederatedAuthenticationFeatureExtensionData fedAuthFeatureData,
                                                bool write /* if false just calculates the length */)
        {
            Debug.Assert(fedAuthFeatureData.libraryType == TdsEnums.FedAuthLibrary.MSAL || fedAuthFeatureData.libraryType == TdsEnums.FedAuthLibrary.SecurityToken,
                "only fed auth library type MSAL and Security Token are supported in writing feature request");

            int dataLen = 0;
            int totalLen = 0;

            // set dataLen and totalLen
            switch (fedAuthFeatureData.libraryType)
            {
                case TdsEnums.FedAuthLibrary.MSAL:
                    dataLen = 2;  // length of feature data = 1 byte for library and echo + 1 byte for workflow
                    break;
                case TdsEnums.FedAuthLibrary.SecurityToken:
                    Debug.Assert(fedAuthFeatureData.accessToken != null, "AccessToken should not be null.");
                    dataLen = 1 + sizeof(int) + fedAuthFeatureData.accessToken.Length; // length of feature data = 1 byte for library and echo, security token length and sizeof(int) for token length itself
                    break;
                default:
                    Debug.Fail("Unrecognized library type for fedauth feature extension request");
                    break;
            }

            totalLen = dataLen + 5; // length of feature id (1 byte), data length field (4 bytes), and feature data (dataLen)

            // write feature id
            if (write)
            {
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_FEDAUTH);

                // set options
                byte options = 0x00;

                // set upper 7 bits of options to indicate fed auth library type
                switch (fedAuthFeatureData.libraryType)
                {
                    case TdsEnums.FedAuthLibrary.MSAL:
                        Debug.Assert(_connHandler._federatedAuthenticationInfoRequested == true, "_federatedAuthenticationInfoRequested field should be true");
                        options |= TdsEnums.FEDAUTHLIB_MSAL << 1;
                        break;
                    case TdsEnums.FedAuthLibrary.SecurityToken:
                        Debug.Assert(_connHandler._federatedAuthenticationRequested == true, "_federatedAuthenticationRequested field should be true");
                        options |= TdsEnums.FEDAUTHLIB_SECURITYTOKEN << 1;
                        break;
                    default:
                        Debug.Fail("Unrecognized FedAuthLibrary type for feature extension request");
                        break;
                }

                options |= (byte)(fedAuthFeatureData.fedAuthRequiredPreLoginResponse == true ? 0x01 : 0x00);

                // write dataLen and options
                WriteInt(dataLen, _physicalStateObj);
                _physicalStateObj.WriteByte(options);

                // write workflow for FedAuthLibrary.MSAL
                // write accessToken for FedAuthLibrary.SecurityToken
                switch (fedAuthFeatureData.libraryType)
                {
                    case TdsEnums.FedAuthLibrary.MSAL:
                        byte workflow = 0x00;
                        switch (fedAuthFeatureData.authentication)
                        {
                            #pragma warning disable 0618 // Type or member is obsolete
                            case SqlAuthenticationMethod.ActiveDirectoryPassword:
                            #pragma warning restore 0618 // Type or member is obsolete
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYPASSWORD;
                                break;
                            case SqlAuthenticationMethod.ActiveDirectoryIntegrated:
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYINTEGRATED;
                                break;
                            case SqlAuthenticationMethod.ActiveDirectoryInteractive:
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYINTERACTIVE;
                                break;
                            case SqlAuthenticationMethod.ActiveDirectoryServicePrincipal:
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYSERVICEPRINCIPAL;
                                break;
                            case SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow:
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYDEVICECODEFLOW;
                                break;
                            case SqlAuthenticationMethod.ActiveDirectoryManagedIdentity:
                            case SqlAuthenticationMethod.ActiveDirectoryMSI:
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYMANAGEDIDENTITY;
                                break;
                            case SqlAuthenticationMethod.ActiveDirectoryDefault:
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYDEFAULT;
                                break;
                            case SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity:
                                workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYWORKLOADIDENTITY;
                                break;
                            default:
                                if (_connHandler._accessTokenCallback != null)
                                {
                                    workflow = TdsEnums.MSALWORKFLOW_ACTIVEDIRECTORYTOKENCREDENTIAL;
                                }
                                else
                                {
                                    Debug.Assert(false, "Unrecognized Authentication type for fedauth MSAL request");
                                }
                                break;
                        }

                        _physicalStateObj.WriteByte(workflow);
                        break;
                    case TdsEnums.FedAuthLibrary.SecurityToken:
                        WriteInt(fedAuthFeatureData.accessToken.Length, _physicalStateObj);
                        _physicalStateObj.WriteByteArray(fedAuthFeatureData.accessToken, fedAuthFeatureData.accessToken.Length, 0);
                        break;
                    default:
                        Debug.Fail("Unrecognized FedAuthLibrary type for feature extension request");
                        break;
                }
            }
            return totalLen;
        }

        internal int WriteTceFeatureRequest(bool write /* if false just calculates the length */)
        {
            int len = 6; // 1byte = featureID, 4bytes = featureData length, 1 bytes = Version

            if (write)
            {
                // Write Feature ID, length of the version# field and TCE Version#
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_TCE);
                WriteInt(1, _physicalStateObj);
                _physicalStateObj.WriteByte(TdsEnums.MAX_SUPPORTED_TCE_VERSION);
            }

            return len; // size of data written
        }

        internal int WriteAzureSQLSupportFeatureRequest(bool write /* if false just calculates the length */)
        {
            int len = 6; // 1byte = featureID, 4bytes = featureData length, 1 bytes = featureData

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_AZURESQLSUPPORT);

                // Feature Data length
                WriteInt(s_featureExtDataAzureSQLSupportFeatureRequest.Length, _physicalStateObj);

                _physicalStateObj.WriteByteArray(s_featureExtDataAzureSQLSupportFeatureRequest, s_featureExtDataAzureSQLSupportFeatureRequest.Length, 0);
            }

            return len;
        }

        internal int WriteDataClassificationFeatureRequest(bool write /* if false just calculates the length */)
        {
            int len = 6; // 1byte = featureID, 4bytes = featureData length, 1 bytes = Version

            if (write)
            {
                // Write Feature ID, length of the version# field and Sensitivity Classification Version#
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_DATACLASSIFICATION);
                WriteInt(1, _physicalStateObj);
                _physicalStateObj.WriteByte(TdsEnums.DATA_CLASSIFICATION_VERSION_MAX_SUPPORTED);
            }

            return len; // size of data written
        }

        internal int WriteGlobalTransactionsFeatureRequest(bool write /* if false just calculates the length */)
        {
            int len = 5; // 1byte = featureID, 4bytes = featureData length

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_GLOBALTRANSACTIONS);
                WriteInt(0, _physicalStateObj); // we don't send any data
            }

            return len;
        }

        internal int WriteUTF8SupportFeatureRequest(bool write /* if false just calculates the length */)
        {
            int len = 5; // 1byte = featureID, 4bytes = featureData length, sizeof(DWORD)

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_UTF8SUPPORT);
                WriteInt(0, _physicalStateObj); // we don't send any data
            }

            return len;
        }

        internal int WriteSQLDNSCachingFeatureRequest(bool write /* if false just calculates the length */)
        {
            int len = 5; // 1byte = featureID, 4bytes = featureData length

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_SQLDNSCACHING);
                WriteInt(0, _physicalStateObj); // we don't send any data
            }

            return len;
        }

        internal int WriteJsonSupportFeatureRequest(bool write /* if false just calculates the length */)
        {
            int len = 6; // 1byte = featureID, 4bytes = featureData length, 1 bytes = Version

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_JSONSUPPORT);

                // Feature Data Length
                WriteInt(1, _physicalStateObj);

                _physicalStateObj.WriteByte(TdsEnums.MAX_SUPPORTED_JSON_VERSION);
            }

            return len;
        }

        /// <summary>
        /// Writes the Vector Support feature request to the physical state object.
        /// The request includes the feature ID, feature data length, and version number.
        /// </summary>
        /// <param name="write">If true, writes the feature request to the physical state object.</param>
        /// <returns>The length of the feature request in bytes.</returns>
        /// <remarks>
        /// The feature request consists of:
        /// - 1 byte for the feature ID.
        /// - 4 bytes for the feature data length.
        /// - 1 byte for the version number.
        /// </remarks>
        internal int WriteVectorSupportFeatureRequest(bool write)
        {
            const int len = 6;

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_VECTORSUPPORT);

                // Feature Data Length
                WriteInt(1, _physicalStateObj);

                // Honor the connection's requested version, including an explicit V1 override
                // of the V2 default.
                _physicalStateObj.WriteByte(
                    VectorTypeSupportUtilities.ToFeatureExtensionVersion(
                        _connHandler.ConnectionOptions.VectorTypeSupport));
            }

            return len;
        }

        /// <summary>
        /// Writes the Enhanced Routing Support feature request to the physical state object.
        /// The request does not contain a payload.
        /// </summary>
        /// <param name="write">If true, writes the feature request to the physical state object.</param>
        /// <returns>The length of the feature request in bytes.</returns>
        internal int WriteEnhancedRoutingSupportFeatureRequest(bool write)
        {
            const int len = 5;

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_ENHANCEDROUTINGSUPPORT);
                // We don't send any data
                WriteInt(0, _physicalStateObj);
            }

            return len;
        }

        /// <summary>
        ///   Writes the User Agent feature request to the physical state
        ///   object.  The request includes the feature ID, feature data length,
        ///   and UCS-2 little-endian encoded payload.
        /// </summary>
        /// <remarks>
        ///   The feature request consists of:
        ///     - 1 byte for the feature ID.
        ///     - 4 bytes for the feature data length.
        ///     - N bytes for the UCS-2 payload
        /// </remarks>
        /// <param name="userAgent">
        ///   UCS-2 little-endian encoded UserAgent payload.
        /// </param>
        /// <param name="write">
        ///   If true, writes the feature request to the physical state object.
        ///   If false, just calculates the length.
        /// </param>
        /// <returns>The length of the feature request in bytes.</returns>
        internal int WriteUserAgentFeatureRequest(ReadOnlyMemory<byte> userAgent,
                                                  bool write)
        {
            // 1 byte (Feature ID) + 4 bytes (Feature Data Length) + N bytes
            // (UCS-2 payload size)
            int totalLen = 1 + 4 + userAgent.Length;

            if (write)
            {
                // Write Feature ID
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_USERAGENT);

                // Feature Data Length
                WriteInt(userAgent.Length, _physicalStateObj);

                // Write encoded UCS-2 payload
                _physicalStateObj.WriteByteSpan(userAgent.Span);
            }

            return totalLen;
        }

        private void WriteLoginData(SqlLogin rec,
                                    TdsEnums.FeatureExtension requestedFeatures,
                                    SessionData recoverySessionData,
                                    FederatedAuthenticationFeatureExtensionData fedAuthFeatureExtensionData,
                                    SqlConnectionEncryptOption encrypt,
                                    byte[] encryptedPassword,
                                    byte[] encryptedChangePassword,
                                    int encryptedPasswordLengthInBytes,
                                    int encryptedChangePasswordLengthInBytes,
                                    bool useFeatureExt,
                                    string userName,
                                    int length,
                                    int featureExOffset,
                                    string clientInterfaceName,
                                    ReadOnlySpan<byte> outSSPI,
                                    ReadOnlyMemory<byte> userAgent)
        {
            try
            {
                WriteInt(length, _physicalStateObj);
                if (recoverySessionData == null)
                {
                    if (encrypt == SqlConnectionEncryptOption.Strict)
                    {
                        WriteUnsignedInt(TdsEnums.TDS80_VERSION, _physicalStateObj);
                    }
                    else
                    {
                        WriteUnsignedInt(TdsEnums.TDS7X_VERSION, _physicalStateObj);
                    }
                }
                else
                {
                    WriteUnsignedInt(recoverySessionData._tdsVersion, _physicalStateObj);
                }
                WriteInt(rec.packetSize, _physicalStateObj);
                WriteInt(TdsEnums.CLIENT_PROG_VER, _physicalStateObj);
                WriteInt(TdsParserStaticMethods.GetCurrentProcessIdForTdsLoginOnly(), _physicalStateObj); //MDAC 84718
                WriteInt(0, _physicalStateObj); // connectionID is unused

                // Log7Flags (DWORD)
                int log7Flags = 0;

                /*
                 Current snapshot from TDS spec with the offsets added:
                    0) fByteOrder:1,                // byte order of numeric data types on client
                    1) fCharSet:1,                  // character set on client
                    2) fFloat:2,                    // Type of floating point on client
                    4) fDumpLoad:1,                 // Dump/Load and BCP enable
                    5) fUseDb:1,                    // USE notification
                    6) fDatabase:1,                 // Initial database fatal flag
                    7) fSetLang:1,                  // SET LANGUAGE notification
                    8) fLanguage:1,                 // Initial language fatal flag
                    9) fODBC:1,                     // Set if client is ODBC driver
                   10) fTranBoundary:1,             // Transaction boundary notification
                   11) fDelegatedSec:1,             // Security with delegation is available
                   12) fUserType:3,                 // Type of user
                   15) fIntegratedSecurity:1,       // Set if client is using integrated security
                   16) fSQLType:4,                  // Type of SQL sent from client
                   20) fOLEDB:1,                    // Set if client is OLEDB driver
                   21) fSpare1:3,                   // first bit used for read-only intent, rest unused
                   24) fResetPassword:1,            // set if client wants to reset password
                   25) fNoNBCAndSparse:1,           // set if client does not support NBC and Sparse column
                   26) fUserInstance:1,             // This connection wants to connect to a SQL "user instance"
                   27) fUnknownCollationHandling:1, // This connection can handle unknown collation correctly.
                   28) fExtension:1                 // Extensions are used
                   32 - total
                */

                // first byte
                log7Flags |= TdsEnums.USE_DB_ON << 5;
                log7Flags |= TdsEnums.INIT_DB_FATAL << 6;
                log7Flags |= TdsEnums.SET_LANG_ON << 7;

                // second byte
                log7Flags |= TdsEnums.INIT_LANG_FATAL << 8;
                log7Flags |= TdsEnums.ODBC_ON << 9;
                if (rec.useReplication)
                {
                    log7Flags |= TdsEnums.REPL_ON << 12;
                }
                if (rec.useSSPI)
                {
                    log7Flags |= TdsEnums.SSPI_ON << 15;
                }

                // third byte
                if (rec.readOnlyIntent)
                {
                    log7Flags |= TdsEnums.READONLY_INTENT_ON << 21; // read-only intent flag is a first bit of fSpare1
                }

                // 4th one
                if (!string.IsNullOrEmpty(rec.newPassword) || (rec.newSecurePassword != null && rec.newSecurePassword.Length != 0))
                {
                    log7Flags |= 1 << 24;
                }
                if (rec.userInstance)
                {
                    log7Flags |= 1 << 26;
                }
                if (useFeatureExt)
                {
                    log7Flags |= 1 << 28;
                }

                WriteInt(log7Flags, _physicalStateObj);
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.TdsLogin|ADV> {0}, TDS Login7 flags = {1}:", ObjectID, log7Flags);

                WriteInt(0, _physicalStateObj);  // ClientTimeZone is not used
                WriteInt(0, _physicalStateObj);  // LCID is unused by server

                // Start writing offset and length of variable length portions
                int offset = TdsEnums.SQL2005_LOG_REC_FIXED_LEN;

                // write offset/length pairs

                // note that you must always set ibHostName since it indicates the beginning of the variable length section of the login record
                WriteShort(offset, _physicalStateObj); // host name offset
                WriteShort(rec.hostName.Length, _physicalStateObj);
                offset += rec.hostName.Length * 2;

                // Only send user/password over if not fSSPI or fed auth MSAL...  If both user/password and SSPI are in login
                // rec, only SSPI is used.  Confirmed same behavior as in luxor.
                if (!rec.useSSPI && !(_connHandler._federatedAuthenticationInfoRequested || _connHandler._federatedAuthenticationRequested))
                {
                    WriteShort(offset, _physicalStateObj);  // userName offset
                    WriteShort(userName.Length, _physicalStateObj);
                    offset += userName.Length * 2;

                    // the encrypted password is a byte array - so length computations different than strings
                    WriteShort(offset, _physicalStateObj); // password offset
                    WriteShort(encryptedPasswordLengthInBytes / 2, _physicalStateObj);
                    offset += encryptedPasswordLengthInBytes;
                }
                else
                {
                    // case where user/password data is not used, send over zeros
                    WriteShort(0, _physicalStateObj);  // userName offset
                    WriteShort(0, _physicalStateObj);
                    WriteShort(0, _physicalStateObj);  // password offset
                    WriteShort(0, _physicalStateObj);
                }

                WriteShort(offset, _physicalStateObj); // app name offset
                WriteShort(rec.applicationName.Length, _physicalStateObj);
                offset += rec.applicationName.Length * 2;

                WriteShort(offset, _physicalStateObj); // server name offset
                WriteShort(rec.serverName.Length, _physicalStateObj);
                offset += rec.serverName.Length * 2;

                WriteShort(offset, _physicalStateObj);
                if (useFeatureExt)
                {
                    WriteShort(4, _physicalStateObj); // length of ibFeatgureExtLong (which is a DWORD)
                    offset += 4;
                }
                else
                {
                    WriteShort(0, _physicalStateObj); // unused (was remote password ?)
                }

                WriteShort(offset, _physicalStateObj); // client interface name offset
                WriteShort(clientInterfaceName.Length, _physicalStateObj);
                offset += clientInterfaceName.Length * 2;

                WriteShort(offset, _physicalStateObj); // language name offset
                WriteShort(rec.language.Length, _physicalStateObj);
                offset += rec.language.Length * 2;

                WriteShort(offset, _physicalStateObj); // database name offset
                WriteShort(rec.database.Length, _physicalStateObj);
                offset += rec.database.Length * 2;

                // UNDONE: NIC address
                // previously we declared the array and simply sent it over - byte[] of 0's
                if (s_nicAddress == null)
                {
                    s_nicAddress = TdsParserStaticMethods.GetNetworkPhysicalAddressForTdsLoginOnly();
                }

                _physicalStateObj.WriteByteArray(s_nicAddress, s_nicAddress.Length, 0);

                WriteShort(offset, _physicalStateObj); // ibSSPI offset
                if (rec.useSSPI)
                {
                    WriteShort(outSSPI.Length, _physicalStateObj);
                    offset += outSSPI.Length;
                }
                else
                {
                    WriteShort(0, _physicalStateObj);
                }

                WriteShort(offset, _physicalStateObj); // DB filename offset
                WriteShort(rec.attachDBFilename.Length, _physicalStateObj);
                offset += rec.attachDBFilename.Length * 2;

                WriteShort(offset, _physicalStateObj); // reset password offset
                WriteShort(encryptedChangePasswordLengthInBytes / 2, _physicalStateObj);

                WriteInt(0, _physicalStateObj);        // reserved for chSSPI

                // write variable length portion
                WriteString(rec.hostName, _physicalStateObj);

                // if we are using SSPI or fed auth MSAL, do not send over username/password, since we will use SSPI instead
                // same behavior as Luxor
                if (!rec.useSSPI && !(_connHandler._federatedAuthenticationInfoRequested || _connHandler._federatedAuthenticationRequested))
                {
                    WriteString(userName, _physicalStateObj);

#if NETFRAMEWORK
                    // Cache offset in packet for tracing.
                    _physicalStateObj._tracePasswordOffset = _physicalStateObj._outBytesUsed;
                    _physicalStateObj._tracePasswordLength = encryptedPasswordLengthInBytes;
#endif

                    if (rec.credential != null)
                    {
                        _physicalStateObj.WriteSecureString(rec.credential.Password);
                    }
                    else
                    {
                        _physicalStateObj.WriteByteArray(encryptedPassword, encryptedPasswordLengthInBytes, 0);
                    }
                }

                WriteString(rec.applicationName, _physicalStateObj);
                WriteString(rec.serverName, _physicalStateObj);

                // write ibFeatureExtLong
                if (useFeatureExt)
                {
                    if ((requestedFeatures & TdsEnums.FeatureExtension.FedAuth) != 0)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TdsLogin|SEC> Sending federated authentication feature request");
                    }

                    WriteInt(featureExOffset, _physicalStateObj);
                }

                WriteString(clientInterfaceName, _physicalStateObj);
                WriteString(rec.language, _physicalStateObj);
                WriteString(rec.database, _physicalStateObj);

                // send over SSPI data if we are using SSPI
                if (rec.useSSPI)
                {
                    _physicalStateObj.WriteByteSpan(outSSPI);
                }

                WriteString(rec.attachDBFilename, _physicalStateObj);
                if (!rec.useSSPI && !(_connHandler._federatedAuthenticationInfoRequested || _connHandler._federatedAuthenticationRequested))
                {
#if NETFRAMEWORK
                    // Cache offset in packet for tracing.
                    _physicalStateObj._traceChangePasswordOffset = _physicalStateObj._outBytesUsed;
                    _physicalStateObj._traceChangePasswordLength = encryptedChangePasswordLengthInBytes;
#endif
                    if (rec.newSecurePassword != null)
                    {
                        _physicalStateObj.WriteSecureString(rec.newSecurePassword);
                    }
                    else
                    {
                        _physicalStateObj.WriteByteArray(encryptedChangePassword, encryptedChangePasswordLengthInBytes, 0);
                    }
                }

                ApplyFeatureExData(
                    requestedFeatures,
                    recoverySessionData,
                    fedAuthFeatureExtensionData,
                    userAgent,
                    useFeatureExt,
                    length,
                    true
                    );
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                // be sure to wipe out our buffer if we started sending stuff
                _physicalStateObj.ResetPacketCounters();
                _physicalStateObj.ResetBuffer();

                throw;
            }
        }

        private int ApplyFeatureExData(TdsEnums.FeatureExtension requestedFeatures,
                                       SessionData recoverySessionData,
                                       FederatedAuthenticationFeatureExtensionData fedAuthFeatureExtensionData,
                                       ReadOnlyMemory<byte> userAgent,
                                       bool useFeatureExt,
                                       int length,
                                       bool write = false)
        {
            if (useFeatureExt)
            {
                checked
                {
                    // NOTE: As part of TDS spec UserAgent feature extension should be the first feature extension in the list.
                    if ((requestedFeatures & TdsEnums.FeatureExtension.UserAgent) != 0)
                    {
                        length += WriteUserAgentFeatureRequest(userAgent, write);
                    }
                    if ((requestedFeatures & TdsEnums.FeatureExtension.SessionRecovery) != 0)
                    {
                        length += WriteSessionRecoveryFeatureRequest(recoverySessionData, write);
                    }
                    if ((requestedFeatures & TdsEnums.FeatureExtension.FedAuth) != 0)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TdsLogin|SEC> Sending federated authentication feature request & wirte = {0}", write);
                        Debug.Assert(fedAuthFeatureExtensionData != null, "fedAuthFeatureExtensionData should not null.");
                        length += WriteFedAuthFeatureRequest(fedAuthFeatureExtensionData, write: write);
                    }
                    if ((requestedFeatures & TdsEnums.FeatureExtension.Tce) != 0)
                    {
                        length += WriteTceFeatureRequest(write);
                    }
                    if ((requestedFeatures & TdsEnums.FeatureExtension.GlobalTransactions) != 0)
                    {
                        length += WriteGlobalTransactionsFeatureRequest(write);
                    }
                    if ((requestedFeatures & TdsEnums.FeatureExtension.AzureSQLSupport) != 0)
                    {
                        length += WriteAzureSQLSupportFeatureRequest(write);
                    }
                    if ((requestedFeatures & TdsEnums.FeatureExtension.DataClassification) != 0)
                    {
                        length += WriteDataClassificationFeatureRequest(write);
                    }
                    if ((requestedFeatures & TdsEnums.FeatureExtension.UTF8Support) != 0)
                    {
                        length += WriteUTF8SupportFeatureRequest(write);
                    }

                    if ((requestedFeatures & TdsEnums.FeatureExtension.SQLDNSCaching) != 0)
                    {
                        length += WriteSQLDNSCachingFeatureRequest(write);
                    }

                    if ((requestedFeatures & TdsEnums.FeatureExtension.JsonSupport) != 0)
                    {
                        length += WriteJsonSupportFeatureRequest(write);
                    }

                    if ((requestedFeatures & TdsEnums.FeatureExtension.VectorSupport) != 0)
                    {
                        length += WriteVectorSupportFeatureRequest(write);
                    }

                    if ((requestedFeatures & TdsEnums.FeatureExtension.EnhancedRoutingSupport) != 0)
                    {
                        length += WriteEnhancedRoutingSupportFeatureRequest(write);
                    }

                    length++; // for terminator
                    if (write)
                    {
                        _physicalStateObj.WriteByte(0xFF); // terminator
                    }
                }
            }

            return length;
        }

        /// <summary>
        /// Send the access token to the server.
        /// </summary>
        /// <param name="fedAuthToken">Type encapsulating a Federated Authentication access token.</param>
        internal void SendFedAuthToken(SqlFedAuthToken fedAuthToken)
        {
            Debug.Assert(fedAuthToken != null, "fedAuthToken cannot be null");
            Debug.Assert(fedAuthToken.AccessToken != null, "fedAuthToken.AccessToken cannot be null");
            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.SendFedAuthToken|SEC> Sending federated authentication token");
            _physicalStateObj._outputMessageType = TdsEnums.MT_FEDAUTH;

            byte[] accessToken = fedAuthToken.AccessToken;

            // Send total length (length of token plus 4 bytes for the token length field)
            // If we were sending a nonce, this would include that length as well
            WriteUnsignedInt((uint)accessToken.Length + sizeof(uint), _physicalStateObj);

            // Send length of token
            WriteUnsignedInt((uint)accessToken.Length, _physicalStateObj);

            // Send federated authentication access token
            _physicalStateObj.WriteByteArray(accessToken, accessToken.Length, 0);

            _physicalStateObj.WritePacket(TdsEnums.HARDFLUSH);
            _physicalStateObj.HasPendingData = true;
            _physicalStateObj._messageStatus = 0;

            _connHandler._federatedAuthenticationRequested = true;
        }

        internal byte[] GetDTCAddress(int timeout, TdsParserStateObject stateObj)
        {
            // If this fails, the server will return a server error - Sameet Agarwal confirmed.
            // Success: DTCAddress returned.  Failure: SqlError returned.

            byte[] dtcAddr = null;

            using (SqlDataReader dtcReader = TdsExecuteTransactionManagerRequest(
                                                        null,
                                                        TdsEnums.TransactionManagerRequestType.GetDTCAddress,
                                                        null,
                                                        TdsEnums.TransactionManagerIsolationLevel.Unspecified,
                                                        timeout, null, stateObj, true))
            {

                Debug.Assert(SniContext.Snix_Read == stateObj.SniContext, $"The SniContext should be Snix_Read but it actually is {stateObj.SniContext}");
                if (dtcReader != null && dtcReader.Read())
                {
                    Debug.Assert(dtcReader.GetName(0) == "TM Address", "TdsParser: GetDTCAddress did not return 'TM Address'");

                    // DTCAddress is of variable size, and does not have a maximum.  So we call GetBytes
                    // to get the length of the dtcAddress, then allocate a byte array of that length,
                    // then call GetBytes again on that byte[] with the length
                    long dtcLength = dtcReader.GetBytes(0, 0, null, 0, 0);

                    //
                    if (dtcLength <= int.MaxValue)
                    {
                        int cb = (int)dtcLength;

                        dtcAddr = new byte[cb];
                        dtcReader.GetBytes(0, 0, dtcAddr, 0, cb);
                    }
#if DEBUG
                    else
                    {
                        Debug.Fail("unexpected length (> Int32.MaxValue) returned from dtcReader.GetBytes");
                        // if we hit this case we'll just return a null address so that the user
                        // will get a transaction enlistment error in the upper layers
                    }
#endif
                }
            }
            return dtcAddr;
        }

        // Propagate the dtc cookie to the server, enlisting the connection.
        internal void PropagateDistributedTransaction(byte[] buffer, int timeout, TdsParserStateObject stateObj)
        {
            // if this fails, the server will return a server error - Sameet Agarwal confirmed
            // Success: server will return done token.  Failure: SqlError returned.

            TdsExecuteTransactionManagerRequest(buffer,
                TdsEnums.TransactionManagerRequestType.Propagate, null,
                TdsEnums.TransactionManagerIsolationLevel.Unspecified, timeout, null, stateObj, true);
        }

        internal SqlDataReader TdsExecuteTransactionManagerRequest(
                    byte[] buffer,
                    TdsEnums.TransactionManagerRequestType request,
                    string transactionName,
                    TdsEnums.TransactionManagerIsolationLevel isoLevel,
                    int timeout,
                    SqlInternalTransaction transaction,
                    TdsParserStateObject stateObj,
                    bool isDelegateControlRequest)
        {
            Debug.Assert(this == stateObj.Parser, "different parsers");

            if (TdsParserState.Broken == State || TdsParserState.Closed == State)
            {
                return null;
            }

            // SQLBUDT #20010853 - Promote, Commit and Rollback requests for
            // delegated transactions often happen while there is an open result
            // set, so we need to handle them by using a different MARS session,
            // otherwise we'll write on the physical state objects while someone
            // else is using it.  When we don't have MARS enabled, we need to
            // lock the physical state object to synchronize its use at least
            // until we increment the open results count.  Once it's been
            // incremented the delegated transaction requests will fail, so they
            // won't stomp on anything.


            Debug.Assert(!_connHandler.ThreadHasParserLockForClose || _connHandler._parserLock.ThreadMayHaveLock, "Thread claims to have parser lock, but lock is not taken");
            bool callerHasConnectionLock = _connHandler.ThreadHasParserLockForClose;   // If the thread already claims to have the parser lock, then we will let the caller handle releasing it
            if (!callerHasConnectionLock)
            {
                _connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                _connHandler.ThreadHasParserLockForClose = true;
            }
            // Capture _asyncWrite (after taking lock) to restore it afterwards
            bool hadAsyncWrites = _asyncWrite;
            try
            {
                // Temporarily disable async writes
                _asyncWrite = false;

                // This validation step MUST be done after locking the connection to guarantee we don't
                //  accidentally execute after the transaction has completed on a different thread.
                if (!isDelegateControlRequest)
                {
                    _connHandler.CheckEnlistedTransactionBinding();
                }

                stateObj._outputMessageType = TdsEnums.MT_TRANS;       // set message type
                stateObj.SetTimeoutSeconds(timeout);

                stateObj.SniContext = SniContext.Snix_Execute;

                const int marsHeaderSize = 18; // 4 + 2 + 8 + 4
                const int totalHeaderLength = 22; // 4 + 4 + 2 + 8 + 4
                Debug.Assert(stateObj._outBytesUsed == stateObj._outputHeaderLen, "Output bytes written before total header length");
                // Write total header length
                WriteInt(totalHeaderLength, stateObj);
                // Write mars header length
                WriteInt(marsHeaderSize, stateObj);
                WriteMarsHeaderData(stateObj, _currentTransaction);

                WriteShort((short)request, stateObj); // write TransactionManager Request type

                bool returnReader = false;

                switch (request)
                {
                    case TdsEnums.TransactionManagerRequestType.GetDTCAddress:
                        WriteShort(0, stateObj);

                        returnReader = true;
                        break;
                    case TdsEnums.TransactionManagerRequestType.Propagate:
                        if (buffer != null)
                        {
                            WriteShort(buffer.Length, stateObj);
                            stateObj.WriteByteArray(buffer, buffer.Length, 0);
                        }
                        else
                        {
                            WriteShort(0, stateObj);
                        }
                        break;
                    case TdsEnums.TransactionManagerRequestType.Begin:
                        Debug.Assert(transaction != null, "Should have specified an internalTransaction when doing a BeginTransaction request!");

                        // Only assign the passed in transaction if it is not equal to the current transaction.
                        // And, if it is not equal, the current actually should be null.  Anything else
                        // is a unexpected state.  The concern here is mainly for the mixed use of
                        // T-SQL and API transactions.  See SQL BU DT 345300 for full details and repro.

                        // Expected states:
                        // 1) _pendingTransaction = null, _currentTransaction = null, non null transaction
                        // passed in on BeginTransaction API call.
                        // 2) _currentTransaction != null, _pendingTransaction = null, non null transaction
                        // passed in but equivalent to _currentTransaction.

                        // #1 will occur on standard BeginTransactionAPI call.  #2 should only occur if
                        // t-sql transaction started followed by a call to SqlConnection.BeginTransaction.
                        // Any other state is unknown.
                        if (_currentTransaction != transaction)
                        {
                            Debug.Assert(_currentTransaction == null || true == _fResetConnection, "We should not have a current Tx at this point");
                            PendingTransaction = transaction;
                        }

                        stateObj.WriteByte((byte)isoLevel);

                        stateObj.WriteByte((byte)(transactionName.Length * 2)); // Write number of bytes (unicode string).
                        WriteString(transactionName, stateObj);
                        break;
                    case TdsEnums.TransactionManagerRequestType.Promote:
                        // No payload - except current transaction in header
                        // Promote returns a DTC cookie.  However, the transaction cookie we use for the
                        // connection does not change after a promote.
                        break;
                    case TdsEnums.TransactionManagerRequestType.Commit:

                        Debug.Assert(transactionName.Length == 0, "Should not have a transaction name on Commit");
                        stateObj.WriteByte((byte)0); // No xact name

                        stateObj.WriteByte(0);  // No flags

                        Debug.Assert(isoLevel == TdsEnums.TransactionManagerIsolationLevel.Unspecified, "Should not have isolation level other than unspecified on Commit!");
                        // WriteByte((byte) 0, stateObj); // IsolationLevel
                        // WriteByte((byte) 0, stateObj); // No begin xact name
                        break;
                    case TdsEnums.TransactionManagerRequestType.Rollback:

                        stateObj.WriteByte((byte)(transactionName.Length * 2)); // Write number of bytes (unicode string).
                        WriteString(transactionName, stateObj);

                        stateObj.WriteByte(0);  // No flags

                        Debug.Assert(isoLevel == TdsEnums.TransactionManagerIsolationLevel.Unspecified, "Should not have isolation level other than unspecified on Commit!");
                        // WriteByte((byte) 0, stateObj); // IsolationLevel
                        // WriteByte((byte) 0, stateObj); // No begin xact name
                        break;
                    case TdsEnums.TransactionManagerRequestType.Save:

                        stateObj.WriteByte((byte)(transactionName.Length * 2)); // Write number of bytes (unicode string).
                        WriteString(transactionName, stateObj);
                        break;
                    default:
                        Debug.Fail("Unexpected TransactionManagerRequest");
                        break;
                }

                Task writeTask = stateObj.WritePacket(TdsEnums.HARDFLUSH);
                Debug.Assert(writeTask == null, "Writes should not pend when writing sync");
                stateObj.HasPendingData = true;
                stateObj._messageStatus = 0;

                SqlDataReader dtcReader = null;
                stateObj.SniContext = SniContext.Snix_Read;
                if (returnReader)
                {
                    dtcReader = new SqlDataReader(null, CommandBehavior.Default);
                    Debug.Assert(this == stateObj.Parser, "different parser");
#if DEBUG
                    // Remove the current owner of stateObj - otherwise we will hit asserts
                    stateObj.Owner = null;
#endif
                    dtcReader.Bind(stateObj);

                    // force consumption of metadata
                    TdsColumnMetadataToken metaData = dtcReader.MetaData;
                }
                else
                {
                    Run(RunBehavior.UntilDone, null, null, null, stateObj);
                }

                // If the retained ID is no longer valid (because we are enlisting in null or a new transaction) then it should be cleared
                if (((request == TdsEnums.TransactionManagerRequestType.Begin) || (request == TdsEnums.TransactionManagerRequestType.Propagate)) && ((transaction == null) || (transaction.TransactionId != _retainedTransactionId)))
                {
                    _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                }

                return dtcReader;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                FailureCleanup(stateObj, e);

                throw;
            }
            finally
            {
                // SQLHotfix 50000518
                // make sure we don't leave temporary fields set when leaving this function
                _pendingTransaction = null;

                _asyncWrite = hadAsyncWrites;

                if (!callerHasConnectionLock)
                {
                    _connHandler.ThreadHasParserLockForClose = false;
                    _connHandler._parserLock.Release();
                }
            }
        }

        internal void FailureCleanup(TdsParserStateObject stateObj, Exception e)
        {
            // _outputPacketNumber is the one-byte TDS header packet number and wraps around, so it
            // cannot tell whether packets were sent. Use the non-wrapping packet count instead.
            bool packetsSent = stateObj._outputPacketCount > 0;
            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.FailureCleanup|ERR> Exception caught on ExecuteXXX: '{0}'", e);

            if (stateObj.HasOpenResult)
            { // SQL BU DT 383773 - need to decrement openResultCount if operation failed.
                stateObj.DecrementOpenResultCount();
            }

            // be sure to wipe out our buffer if we started sending stuff
            stateObj.ResetBuffer();
            stateObj.ResetPacketCounters();

            if (packetsSent && _state == TdsParserState.OpenLoggedIn)
            {
                Debug.Assert(_connHandler._parserLock.ThreadMayHaveLock, "Should not be calling into FailureCleanup without first taking the parser lock");

                bool originalThreadHasParserLock = _connHandler.ThreadHasParserLockForClose;
                try
                {
                    // Dev11 Bug 385286 : ExecuteNonQueryAsync hangs when trying to write a parameter which generates ArgumentException and while handling that exception the server disconnects the connection
                    // Need to set this to true such that if we have an error sending\processing the attention, we won't deadlock ourselves
                    _connHandler.ThreadHasParserLockForClose = true;

                    // At least one packet of the request was already sent to the server, so we need
                    // to send an attention and process the attention ack.
                    stateObj.SendAttention();
                    ProcessAttention(stateObj);
                }
                finally
                {
                    // Reset the ThreadHasParserLock value in case our caller expects it to be set\not set
                    _connHandler.ThreadHasParserLockForClose = originalThreadHasParserLock;
                }
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.FailureCleanup|ERR> Exception rethrown.");
            }
        }

        // timeout is in seconds; zero or less means no timeout.
        internal Task TdsExecuteSQLBatch(string text, int timeout, SqlNotificationRequest notificationRequest, TdsParserStateObject stateObj, bool sync, bool callerHasConnectionLock = false, byte[] enclavePackage = null)
            => TdsExecuteSQLBatchWithMillisecondTimeout(text, (long)timeout * 1000L, notificationRequest, stateObj, sync, callerHasConnectionLock, enclavePackage);

        // timeoutMilliseconds is in milliseconds; zero or less means no timeout.
        internal Task TdsExecuteSQLBatchWithMillisecondTimeout(string text, long timeoutMilliseconds, SqlNotificationRequest notificationRequest, TdsParserStateObject stateObj, bool sync, bool callerHasConnectionLock = false, byte[] enclavePackage = null)
        {
            if (TdsParserState.Broken == State || TdsParserState.Closed == State)
            {
                return null;
            }

            if (stateObj.BcpLock)
            {
                throw SQL.ConnectionLockedForBcpEvent();
            }

            // SQLBUDT #20010853 - Promote, Commit and Rollback requests for
            // delegated transactions often happen while there is an open result
            // set, so we need to handle them by using a different MARS session,
            // otherwise we'll write on the physical state objects while someone
            // else is using it.  When we don't have MARS enabled, we need to
            // lock the physical state object to synchronize its use at least
            // until we increment the open results count.  Once it's been
            // incremented the delegated transaction requests will fail, so they
            // won't stomp on anything.

            // Only need to take the lock if neither the thread nor the caller claims to already have it
            bool needToTakeParserLock = (!callerHasConnectionLock) && (!_connHandler.ThreadHasParserLockForClose);
            Debug.Assert(!_connHandler.ThreadHasParserLockForClose || sync, "Thread shouldn't claim to have the parser lock if we are doing async writes");     // Since we have the possibility of pending with async writes, make sure the thread doesn't claim to already have the lock
            Debug.Assert(needToTakeParserLock || _connHandler._parserLock.ThreadMayHaveLock, "Thread or caller claims to have connection lock, but lock is not taken");

            bool releaseConnectionLock = false;
            if (needToTakeParserLock)
            {
                _connHandler._parserLock.Wait(canReleaseFromAnyThread: !sync);
                releaseConnectionLock = true;
            }

            // Switch the writing mode
            // NOTE: We are not turning off async writes when we complete since SqlBulkCopy uses this method and expects _asyncWrite to not change
            _asyncWrite = !sync;

            try
            {
                // Check that the connection is still alive
                if ((_state == TdsParserState.Closed) || (_state == TdsParserState.Broken))
                {
                    throw ADP.ClosedConnectionError();
                }

                // This validation step MUST be done after locking the connection to guarantee we don't
                //  accidentally execute after the transaction has completed on a different thread.
                _connHandler.CheckEnlistedTransactionBinding();

                stateObj.SetTimeoutMilliseconds(timeoutMilliseconds);

                if ((!_fMARS) && (_physicalStateObj.HasOpenResult))
                {
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TdsExecuteSQLBatch|ERR> Potential multi-threaded misuse of connection, non-MARs connection with an open result {0}", ObjectID);
                }
                stateObj.SniContext = SniContext.Snix_Execute;

                WriteRPCBatchHeaders(stateObj, notificationRequest);

                stateObj._outputMessageType = TdsEnums.MT_SQL;

                WriteEnclaveInfo(stateObj, enclavePackage);

                WriteString(text, text.Length, 0, stateObj);

                Task executeTask = stateObj.ExecuteFlush();
                if (executeTask == null)
                {
                    stateObj.SniContext = SniContext.Snix_Read;
                }
                else
                {
                    Debug.Assert(!sync, "Should not have gotten a Task when writing in sync mode");

                    // Need to wait for flush - continuation will unlock the connection
                    bool taskReleaseConnectionLock = releaseConnectionLock;
                    releaseConnectionLock = false;
                    return executeTask.ContinueWith(
                        static (Task task, object state) =>
                        {
                            Debug.Assert(!task.IsCanceled, "Task should not be canceled");
                            var parameters = (Tuple<TdsParser, TdsParserStateObject, SqlConnectionInternal>)state;
                            TdsParser parser = parameters.Item1;
                            TdsParserStateObject tdsParserStateObject = parameters.Item2;
                            SqlConnectionInternal internalConnectionTds = parameters.Item3;
                            try
                            {
                                if (task.IsFaulted)
                                {
                                    parser.FailureCleanup(tdsParserStateObject, task.Exception.InnerException);
                                    throw task.Exception.InnerException;
                                }
                                else
                                {
                                    tdsParserStateObject.SniContext = SniContext.Snix_Read;
                                }
                            }
                            finally
                            {
                                internalConnectionTds?._parserLock.Release();
                            }
                        },
                        Tuple.Create(this, stateObj, taskReleaseConnectionLock ? _connHandler : null),
                        TaskScheduler.Default
                    );
                }

                // Finished sync
                return null;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                FailureCleanup(stateObj, e);

                throw;
            }
            finally
            {
                if (releaseConnectionLock)
                {
                    _connHandler._parserLock.Release();
                }
            }
        }

        internal Task TdsExecuteRPC(SqlCommand cmd, IList<_SqlRPC> rpcArray, int timeout, bool inSchema, SqlNotificationRequest notificationRequest, TdsParserStateObject stateObj, bool isCommandProc, bool sync = true,
            TaskCompletionSource<object> completion = null, int startRpc = 0, int startParam = 0)
        {
            bool firstCall = (completion == null);
            bool releaseConnectionLock = false;

            Debug.Assert(cmd != null, @"cmd cannot be null inside TdsExecuteRPC");
            Debug.Assert(!firstCall || startRpc == 0, "startRpc is not 0 on first call");
            Debug.Assert(!firstCall || startParam == 0, "startParam is not 0 on first call");
            Debug.Assert(!firstCall || !_connHandler.ThreadHasParserLockForClose, "Thread should not already have connection lock");
            Debug.Assert(firstCall || _connHandler._parserLock.ThreadMayHaveLock, "Connection lock not taken after the first call");
            try
            {
                _SqlRPC rpcext = null;
                int tempLen;

                // SQLBUDT #20010853 - Promote, Commit and Rollback requests for
                // delegated transactions often happen while there is an open result
                // set, so we need to handle them by using a different MARS session,
                // otherwise we'll write on the physical state objects while someone
                // else is using it.  When we don't have MARS enabled, we need to
                // lock the physical state object to synchronize its use at least
                // until we increment the open results count.  Once it's been
                // incremented the delegated transaction requests will fail, so they
                // won't stomp on anything.


                if (firstCall)
                {
                    _connHandler._parserLock.Wait(canReleaseFromAnyThread: !sync);
                    releaseConnectionLock = true;
                }
                try
                {
                    // Ensure that connection is alive
                    if ((TdsParserState.Broken == State) || (TdsParserState.Closed == State))
                    {
                        throw ADP.ClosedConnectionError();
                    }

                    // This validation step MUST be done after locking the connection to guarantee we don't
                    //  accidentally execute after the transaction has completed on a different thread.
                    if (firstCall)
                    {
                        _asyncWrite = !sync;

                        _connHandler.CheckEnlistedTransactionBinding();

                        stateObj.SetTimeoutSeconds(timeout);

                        if ((!_fMARS) && (_physicalStateObj.HasOpenResult))
                        {
                            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TdsExecuteRPC|ERR> Potential multi-threaded misuse of connection, non-MARs connection with an open result {0}", ObjectID);
                        }

                        stateObj.SniContext = SniContext.Snix_Execute;

                            WriteRPCBatchHeaders(stateObj, notificationRequest);

                        stateObj._outputMessageType = TdsEnums.MT_RPC;
                    }

                    for (int ii = startRpc; ii < rpcArray.Count; ii++)
                    {
                        rpcext = rpcArray[ii];

                        if (startParam == 0 || ii > startRpc)
                        {
                            if (rpcext.ProcID != 0)
                            {
                                // Encode the procedure ID instead of sending its name.
                                Debug.Assert(rpcext.ProcID < 255, "rpcExec:ProcID can't be larger than 255");
                                WriteShort(0xffff, stateObj);
                                WriteShort((short)(rpcext.ProcID), stateObj);
                            }
                            else
                            {
                                Debug.Assert(!string.IsNullOrEmpty(rpcext.rpcName), "must have an RPC name");
                                tempLen = rpcext.rpcName.Length;
                                WriteShort(tempLen, stateObj);
                                WriteString(rpcext.rpcName, tempLen, 0, stateObj);
                            }

                            // Options
                            WriteShort((short)rpcext.options, stateObj);

                            byte[] enclavePackage = cmd.enclavePackage != null ? cmd.enclavePackage.EnclavePackageBytes : null;
                            WriteEnclaveInfo(stateObj, enclavePackage);
                        }

                        // Stream out parameters
                        int parametersLength = rpcext.userParamCount + rpcext.systemParamCount;

                        bool isAdvancedTraceOn = SqlClientEventSource.Log.IsAdvancedTraceOn();
                        bool enableOptimizedParameterBinding = cmd.EnableOptimizedParameterBinding && cmd.CommandType == CommandType.Text;

                        for (int i = (ii == startRpc) ? startParam : 0; i < parametersLength; i++)
                        {
                            byte options = 0;
                            SqlParameter param = rpcext.GetParameterByIndex(i, out options);
                            // Since we are reusing the parameters array, we cannot rely on length to indicate no of parameters.
                            if (param == null)
                            {
                                break;      // End of parameters for this execute
                            }

                            ParameterDirection parameterDirection = param.Direction;

                            if (param.ForceColumnEncryption)
                            {
                                // Throw an exception if ForceColumnEncryption is set on a parameter and the ColumnEncryption is not enabled on SqlConnection or SqlCommand
                                if (
                                    !(cmd.ColumnEncryptionSetting == SqlCommandColumnEncryptionSetting.Enabled
                                    ||
                                    (cmd.ColumnEncryptionSetting == SqlCommandColumnEncryptionSetting.UseConnectionSetting && cmd.Connection.IsColumnEncryptionSettingEnabled))
                                )
                                {
                                    throw SQL.ParamInvalidForceColumnEncryptionSetting(param.ParameterName, rpcext.GetCommandTextOrRpcName());
                                }

                                // Check if the applications wants to force column encryption to avoid sending sensitive data to server
                                if (param.CipherMetadata == null && (parameterDirection == ParameterDirection.Input || parameterDirection == ParameterDirection.InputOutput))
                                {
                                    // Application wants a parameter to be encrypted before sending it to server, however server doesnt think this parameter needs encryption.
                                    throw SQL.ParamUnExpectedEncryptionMetadata(param.ParameterName, rpcext.GetCommandTextOrRpcName());
                                }
                            }

                            if (enableOptimizedParameterBinding && (parameterDirection == ParameterDirection.Output || parameterDirection == ParameterDirection.InputOutput))
                            {
                                if (rpcext.ProcID == TdsEnums.RPC_PROCID_PREPEXEC && i == 0)
                                {
                                    // The output plan handle is internal, not a user-supplied parameter.
                                    throw SQL.PrepareNotSupportedForOptimizedBinding();
                                }

                                throw SQL.ParameterDirectionInvalidForOptimizedBinding(param.ParameterName);
                            }

                            // Validate parameters are not variable length without size and with null value.  MDAC 66522
                            param.Validate(i, isCommandProc);

                            // type (parameter record stores the MetaType class which is a helper that encapsulates all the type information we need here)
                            MetaType mt = param.InternalMetaType;

                            if (mt.IsStructuredType)
                            {
                                WriteSmiParameter(param, i, 0 != (options & TdsEnums.RPC_PARAM_DEFAULT), stateObj, enableOptimizedParameterBinding, isAdvancedTraceOn);
                                continue;
                            }

                            Task writeParamTask = TDSExecuteRPCAddParameter(stateObj, param, mt, options, cmd, enableOptimizedParameterBinding);

                            if (!sync)
                            {
                                if (writeParamTask == null)
                                {
                                    writeParamTask = stateObj.WaitForAccumulatedWrites();
                                }

                                if (writeParamTask != null)
                                {
                                    Task task = null;
                                    if (completion == null)
                                    {
                                        completion = new TaskCompletionSource<object>();
                                        task = completion.Task;
                                    }

                                    TDSExecuteRPCParameterSetupWriteCompletion(
                                        cmd,
                                        rpcArray,
                                        timeout,
                                        inSchema,
                                        notificationRequest,
                                        stateObj,
                                        isCommandProc,
                                        sync,
                                        completion,
                                        ii,
                                        i + 1,
                                        writeParamTask
                                    );

                                    // Take care of releasing the locks
                                    if (releaseConnectionLock)
                                    {
                                        task.ContinueWith(
                                            static (Task _, object state) => ((SqlConnectionInternal)state)._parserLock.Release(),
                                            state: _connHandler,
                                            TaskScheduler.Default
                                        );
                                        releaseConnectionLock = false;
                                    }

                                    return task;
                                }
                            }
#if DEBUG
                            else
                            {
                                Debug.Assert(writeParamTask == null, "Should not have a task when executing sync");
                            }
#endif
                        } // parameter for loop

                        // If this is not the last RPC we are sending, add the batch flag
                        if (ii < (rpcArray.Count - 1))
                        {
                            stateObj.WriteByte(TdsEnums.SQL2005_RPCBATCHFLAG);
                        }
                    } // rpc for loop

                    Task execFlushTask = stateObj.ExecuteFlush();
                    Debug.Assert(!sync || execFlushTask == null, "Should not get a task when executing sync");
                    if (execFlushTask != null)
                    {
                        Task task = null;

                        if (completion == null)
                        {
                            completion = new TaskCompletionSource<object>();
                            task = completion.Task;
                        }

                        TDSExecuteRPCParameterSetupFlushCompletion(stateObj, completion, execFlushTask, releaseConnectionLock);

                        // TDSExecuteRPCParameterSetupFlushCompletion calling ExecuteFlushTaskCallback will take care of the locks for us
                        releaseConnectionLock = false;

                        return task;
                    }
                }
                catch (Exception e)
                {
                    FailureCleanup(stateObj, e);
                    throw;
                }
                FinalizeExecuteRPC(stateObj);
                if (completion != null)
                {
                    completion.SetResult(null);
                }
                return null;
            }
            catch (Exception e)
            {
                FinalizeExecuteRPC(stateObj);
                if (completion != null)
                {
                    completion.SetException(e);
                    return null;
                }
                else
                {
                    throw;
                }
            }
            finally
            {
                Debug.Assert(firstCall || !releaseConnectionLock, "Shouldn't be releasing locks synchronously after the first call");
                if (releaseConnectionLock)
                {
                    _connHandler._parserLock.Release();
                }
            }
        }

        private Task TDSExecuteRPCAddParameter(TdsParserStateObject stateObj, SqlParameter param, MetaType mt, byte options, SqlCommand command, bool isAnonymous)
        {
            int tempLen;
            object value = null;
            bool isNull = true;
            bool isSqlVal = false;
            bool isDataFeed = false;
            // if we have an output param, set the value to null so we do not send it across to the server
            if (param.Direction == ParameterDirection.Output)
            {
                isSqlVal = param.ParameterIsSqlType;  // We have to forward the TYPE info, we need to know what type we are returning.  Once we null the parameter we will no longer be able to distinguish what type were seeing.

                // Output parameter of SqlDbType vector are defined through SqlParameter.Value.
                // This check ensures that we do not discard the parameter value when SqlDbType is vector.
                if (mt.SqlDbType != SqlDbTypeExtensions.Vector)
                {
                    param.Value = null;
                }
                param.ParameterIsSqlType = isSqlVal;
            }
            else
            {
                value = param.GetCoercedValue();
                isNull = param.IsNull;
                if (!isNull)
                {
                    isSqlVal = param.CoercedValueIsSqlType;
                    isDataFeed = param.CoercedValueIsDataFeed;
                }
            }

            WriteParameterName(param.ParameterName, stateObj, isAnonymous);

            // Write parameter status
            stateObj.WriteByte(options);

            // MaxLen field is only written out for non-fixed length data types
            // use the greater of the two sizes for maxLen
            int actualSize;
            int size = mt.IsSizeInCharacters ? param.GetParameterSize() * 2 : param.GetParameterSize();

            //for UDTs, we calculate the length later when we get the bytes. This is a really expensive operation
            if (mt.TDSType != TdsEnums.SQLUDT)
            {
                // getting the actualSize is expensive, cache here and use below
                actualSize = param.GetActualSize();
            }
            else
            {
                actualSize = 0; //get this later
            }

            byte precision = 0;
            byte scale = 0;

            // scale and precision are only relevant for numeric and decimal types
            // adjust the actual value scale and precision to match the user specified
            if (mt.SqlDbType == SqlDbType.Decimal)
            {
                precision = param.GetActualPrecision();
                scale = param.GetActualScale();

                if (precision > TdsEnums.MAX_NUMERIC_PRECISION)
                {
                    throw SQL.PrecisionValueOutOfRange(precision);
                }

                // bug 49512, make sure the value matches the scale the user enters
                if (!isNull)
                {
                    SqlDecimal adjustedValue;

                    if (isSqlVal)
                    {
                        adjustedValue = AdjustSqlDecimalScale((SqlDecimal)value, scale);
                    }
                    else
                    {
                        // If we encounter a System.Decimal at this point, we always convert it to
                        // a SqlDecimal. It's necessary in order to adjust the scale and to be able
                        // to transport the full range of numeric(38,X) values without overflowing.
                        adjustedValue = AdjustDecimalScale((decimal)value, scale);
                        isSqlVal = true;
                    }

                    // If Precision is specified, verify value precision vs param precision
                    if (precision != 0)
                    {
                        // Precision metadata can overstate zero's required digits.
                        // Compare magnitudes to recognize negative zero as well.
                        if (precision < adjustedValue.Precision &&
                            (SqlDecimal.Abs(adjustedValue) != new SqlDecimal(0)).IsTrue)
                        {
                            throw ADP.ParameterValueOutOfRange(adjustedValue);
                        }
                    }

                    value = adjustedValue;
                }
            }

            bool isParameterEncrypted = 0 != (options & TdsEnums.RPC_PARAM_ENCRYPTED);

            // Additional information we need to send over wire to the server when writing encrypted parameters.
            SqlColumnEncryptionInputParameterInfo encryptedParameterInfoToWrite = null;

            // If the parameter is encrypted, we need to encrypt the value.
            if (isParameterEncrypted)
            {
                Debug.Assert(mt.TDSType != TdsEnums.SQLVARIANT &&
                    mt.TDSType != TdsEnums.SQLUDT &&
                    mt.TDSType != TdsEnums.SQLXMLTYPE &&
                    mt.TDSType != TdsEnums.SQLIMAGE &&
                    mt.TDSType != TdsEnums.SQLTEXT &&
                    mt.TDSType != TdsEnums.SQLNTEXT &&
                    mt.TDSType != TdsEnums.SQLJSON, "Type unsupported for encryption");

                byte[] serializedValue = null;
                byte[] encryptedValue = null;

                if (!isNull)
                {
                    try
                    {
                        if (isSqlVal)
                        {
                            serializedValue = SerializeUnencryptedSqlValue(value, mt, actualSize, param.Offset, param.NormalizationRuleVersion, stateObj);
                        }
                        else
                        {
                            // for codePageEncoded types, WriteValue simply expects the number of characters
                            // For plp types, we also need the encoded byte size
                            serializedValue = SerializeUnencryptedValue(value, mt, param.GetActualScale(), actualSize, param.Offset, isDataFeed, param.NormalizationRuleVersion, stateObj);
                        }

                        Debug.Assert(serializedValue != null, "serializedValue should not be null in TdsExecuteRPC.");
                        encryptedValue = SqlSecurityUtility.EncryptWithKey(serializedValue, param.CipherMetadata, _connHandler.Connection, command);
                    }
                    catch (Exception e)
                    {
                        throw SQL.ParamEncryptionFailed(param.ParameterName, null, e);
                    }

                    Debug.Assert(encryptedValue != null && encryptedValue.Length > 0,
                        "encryptedValue should not be null or empty in TdsExecuteRPC.");
                }
                else
                {
                    encryptedValue = null;
                }

                // Change the datatype to varbinary(max).
                // Since we don't know the size of the encrypted parameter on the server side, always set to (max).
                //
                mt = MetaType.MetaMaxVarBinary;
                size = -1;
                actualSize = (encryptedValue == null) ? 0 : encryptedValue.Length;

                encryptedParameterInfoToWrite = new SqlColumnEncryptionInputParameterInfo(param.GetMetadataForTypeInfo(),
                                                                                          param.CipherMetadata);

                // Set the value to the encrypted value and mark isSqlVal as false for VARBINARY encrypted value.
                value = encryptedValue;
                isSqlVal = false;
            }

            Debug.Assert(isParameterEncrypted == (encryptedParameterInfoToWrite != null),
                              "encryptedParameterInfoToWrite can be not null if and only if isParameterEncrypted is true.");

            Debug.Assert(!isSqlVal || !isParameterEncrypted, "isParameterEncrypted can be true only if isSqlVal is false.");

            // fixup the types by using the NullableType property of the MetaType class
            //
            // following rules should be followed based on feedback from the M-SQL team
            // 1) always use the BIG* types (ex: instead of SQLCHAR use SQLBIGCHAR)
            // 2) always use nullable types (ex: instead of SQLINT use SQLINTN)
            // 3) DECIMALN should always be sent as NUMERICN
            //
            stateObj.WriteByte(mt.NullableType);

            // handle variants here: the SQLVariant writing routine will write the maxlen and actual len columns
            if (mt.TDSType == TdsEnums.SQLVARIANT)
            {
                // devnote: Do we ever hit this codepath? Yes, when a null value is being written out via a sql variant
                // param.GetActualSize is not used
                WriteSqlVariantValue(isSqlVal ? MetaType.GetComValueFromSqlVariant(value) : value, param.GetActualSize(), param.Offset, stateObj);
                return null;
            }

            int codePageByteSize = 0;
            int maxsize = 0;

            if (mt.IsAnsiType)
            {
                // Avoid the following code block if ANSI but unfilled LazyMat blob
                if ((!isNull) && (!isDataFeed))
                {
                    string s;

                    if (isSqlVal)
                    {
                        if (value is SqlString sqlString)
                        {
                            s = sqlString.Value;
                        }
                        else
                        {
                            Debug.Assert(value is SqlChars, "Unknown value for Ansi datatype");
                            s = new string(((SqlChars)value).Value);
                        }
                    }
                    else
                    {
                        s = (string)value;
                    }

                    codePageByteSize = GetEncodingCharLength(s, actualSize, param.Offset, _defaultEncoding);
                }

                if (mt.IsPlp)
                {
                    WriteShort(TdsEnums.SQL_USHORTVARMAXLEN, stateObj);
                }
                else
                {
                    maxsize = (size > codePageByteSize) ? size : codePageByteSize;
                    if (maxsize == 0)
                    {
                        // Avoid zero maximum lengths; Unicode types need at least two bytes (SQL9 - 682322).
                        if (mt.IsNCharType)
                        {
                            maxsize = 2;
                        }
                        else
                        {
                            maxsize = 1;
                        }
                    }

                    WriteParameterVarLen(mt, maxsize, isNull: false, stateObj);
                }
            }
            else
            {
                // If type timestamp - treat as fixed type and always send over timestamp length, which is 8.
                // For fixed types, we either send null or fixed length for type length.  We want to match that
                // behavior for timestamps.  However, in the case of null, we still must send 8 because if we
                // send null we will not receive a output val.  You can send null for fixed types and still
                // receive a output value, but not for variable types.  So, always send 8 for timestamp because
                // while the user sees it as a fixed type, we are actually representing it as a bigbinary which
                // is variable.
                if (mt.SqlDbType == SqlDbType.Timestamp)
                {
                    WriteParameterVarLen(mt, TdsEnums.TEXT_TIME_STAMP_LEN, false, stateObj);
                }
                else if (mt.SqlDbType == SqlDbType.Udt)
                {
                    int maxSupportedSize = int.MaxValue;
                    byte[] udtVal = null;

                    if (string.IsNullOrEmpty(param.UdtTypeName))
                    {
                        throw SQL.MustSetUdtTypeNameForUdtParams();
                    }

                    if (!isNull)
                    {
                        // When writing UDT parameter values to the TDS stream, allow sending byte[] or SqlBytes
                        // directly to the server and not reject them as invalid. This allows users to handle
                        // serialization and deserialization logic without having to have SqlClient be aware of
                        // the types and without using inefficient text representations.
                        if (value is byte[] rawBytes)
                        {
                            udtVal = rawBytes;
                        }
                        else if (value is SqlBytes sqlBytes)
                        {
                            switch (sqlBytes.Storage)
                            {
                                case StorageState.Buffer:
                                    // use the buffer directly, the only way to create it is with the correctly sized byte array
                                    udtVal = sqlBytes.Buffer;
                                    break;
                                case StorageState.Stream:
                                case StorageState.UnmanagedBuffer:
                                    // allocate a new byte array to store the data
                                    udtVal = sqlBytes.Value;
                                    break;
                            }
                        }
                        else
                        {
                            udtVal = _connHandler.Connection.GetBytes(value, out maxsize);
                        }

                        Debug.Assert(udtVal != null, "GetBytes returned null instance. Make sure that it always returns non-null value");
                        size = udtVal.Length;

                        if (size >= maxSupportedSize && maxsize != -1)
                        {
                            throw SQL.UDTInvalidSize(maxsize, maxSupportedSize);
                        }
                    }

                    // Split the input name. TypeName is returned as single 3 part name during DeriveParameters.
                    // NOTE: ParseUdtTypeName throws if format is incorrect
                    string[] names = SqlParameter.ParseTypeName(param.UdtTypeName, isUdtTypeName: true);
                    if (!string.IsNullOrEmpty(names[0]) && TdsEnums.MAX_SERVERNAME < names[0].Length)
                    {
                        throw ADP.ArgumentOutOfRange(nameof(names));
                    }
                    if (!string.IsNullOrEmpty(names[1]) && TdsEnums.MAX_SERVERNAME < names[names.Length - 2].Length)
                    {
                        throw ADP.ArgumentOutOfRange(nameof(names));
                    }
                    if (TdsEnums.MAX_SERVERNAME < names[2].Length)
                    {
                        throw ADP.ArgumentOutOfRange(nameof(names));
                    }

                    WriteUDTMetaData(value, names[0], names[1], names[2], stateObj);

                    // UNDONE - re-org to use code below to write value!
                    if (!isNull)
                    {
                        WriteUnsignedLong((ulong)udtVal.Length, stateObj); // PLP length
                        if (udtVal.Length > 0)
                        { // Only write chunk length if its value is greater than 0
                            WriteInt(udtVal.Length, stateObj); // Chunk length
                            stateObj.WriteByteArray(udtVal, udtVal.Length, 0); // Value
                        }
                        WriteInt(0, stateObj); // Terminator
                    }
                    else
                    {
                        WriteUnsignedLong(TdsEnums.SQL_PLP_NULL, stateObj); // PLP Null.
                    }
                    return null; // End of UDT - continue to next parameter.
                                 // UNDONE - need to re-org not to continue at a later point in time.
                }
                else if (mt.IsPlp)
                {
                    if (mt.SqlDbType != SqlDbType.Xml && mt.SqlDbType != SqlDbTypeExtensions.Json)
                    {
                        WriteShort(TdsEnums.SQL_USHORTVARMAXLEN, stateObj);
                    }
                }
                else if ((!mt.IsVarTime) && (mt.SqlDbType != SqlDbType.Date))
                {   // Time, Date, DateTime2, DateTimeoffset do not have the size written out
                    maxsize = (size > actualSize) ? size : actualSize;
                    if (maxsize == 0)
                    {
                        // Avoid zero maximum lengths; Unicode types need at least two bytes (SQL9 - 682322).
                        if (mt.IsNCharType)
                        {
                            maxsize = 2;
                        }
                        else
                        {
                            maxsize = 1;
                        }
                    }

                    if (mt.SqlDbType == SqlDbTypeExtensions.Vector)
                    {
                        // For vector type we need to write the size in bytes required to represent
                        // vector value when communicating with SQL Server.
                        var sqlVectorProps = ((ISqlVector)param.Value);
                        maxsize = sqlVectorProps.Size;
                    }

                    WriteParameterVarLen(mt, maxsize, isNull: false, stateObj);
                }
            }

            // scale and precision are only relevant for numeric and decimal types
            if (mt.SqlDbType == SqlDbType.Decimal)
            {
                if (0 == precision)
                {
                    stateObj.WriteByte(TdsEnums.DEFAULT_NUMERIC_PRECISION);
                }
                else
                {
                    stateObj.WriteByte(precision);
                }

                stateObj.WriteByte(scale);
            }
            else if (mt.IsVarTime)
            {
                stateObj.WriteByte(param.GetActualScale());
            }
            else if (mt.SqlDbType == SqlDbTypeExtensions.Vector)
            {
                // For vector type we need to write scale as the element type of the vector.
                stateObj.WriteByte(((ISqlVector)param.Value).ElementType);
            }

            // write out collation or xml metadata

            if ((mt.SqlDbType == SqlDbType.Xml || mt.SqlDbType == SqlDbTypeExtensions.Json))
            {
                if (mt.SqlDbType == SqlDbType.Xml)
                {
                    if (!string.IsNullOrEmpty(param.XmlSchemaCollectionDatabase) ||
                        !string.IsNullOrEmpty(param.XmlSchemaCollectionOwningSchema) ||
                        !string.IsNullOrEmpty(param.XmlSchemaCollectionName))
                    {
                        stateObj.WriteByte(1);   //Schema present flag

                        if (!string.IsNullOrEmpty(param.XmlSchemaCollectionDatabase))
                        {
                            tempLen = (param.XmlSchemaCollectionDatabase).Length;
                            stateObj.WriteByte((byte)(tempLen));
                            WriteString(param.XmlSchemaCollectionDatabase, tempLen, 0, stateObj);
                        }
                        else
                        {
                            stateObj.WriteByte(0);       // No dbname
                        }

                        if (!string.IsNullOrEmpty(param.XmlSchemaCollectionOwningSchema))
                        {
                            tempLen = (param.XmlSchemaCollectionOwningSchema).Length;
                            stateObj.WriteByte((byte)(tempLen));
                            WriteString(param.XmlSchemaCollectionOwningSchema, tempLen, 0, stateObj);
                        }
                        else
                        {
                            stateObj.WriteByte(0);      // no xml schema name
                        }
                        if (!string.IsNullOrEmpty(param.XmlSchemaCollectionName))
                        {
                            tempLen = (param.XmlSchemaCollectionName).Length;
                            WriteShort((short)(tempLen), stateObj);
                            WriteString(param.XmlSchemaCollectionName, tempLen, 0, stateObj);
                        }
                        else
                        {
                            WriteShort(0, stateObj);       // No xml schema collection name
                        }

                    }
                    else
                    {
                        stateObj.WriteByte(0);       // No schema
                    }
                }
            }
            else if (mt.IsCharType && mt.SqlDbType != SqlDbTypeExtensions.Json)
            {
                // if it is not supplied, simply write out our default collation, otherwise, write out the one attached to the parameter
                SqlCollation outCollation = (param.Collation != null) ? param.Collation : _defaultCollation;
                Debug.Assert(_defaultCollation != null, "_defaultCollation is null!");

                WriteUnsignedInt(outCollation._info, stateObj);
                stateObj.WriteByte(outCollation._sortId);
            }

            if (0 == codePageByteSize)
            {
                WriteParameterVarLen(mt, actualSize, isNull, stateObj, isDataFeed);
            }
            else
            {
                WriteParameterVarLen(mt, codePageByteSize, isNull, stateObj, isDataFeed);
            }

            Task writeParamTask = null;
            // write the value now
            if (!isNull)
            {
                if (isSqlVal)
                {
                    writeParamTask = WriteSqlValue(value, mt, actualSize, codePageByteSize, param.Offset, stateObj);
                }
                else
                {
                    // for codePageEncoded types, WriteValue simply expects the number of characters
                    // For plp types, we also need the encoded byte size
                    // For vector type we need to write scale as the element type of the vector.
                    byte writeScale = mt.SqlDbType == SqlDbTypeExtensions.Vector ? ((ISqlVector)param.Value).ElementType : param.GetActualScale();
                    writeParamTask = WriteValue(value, mt, isParameterEncrypted ? (byte)0 : writeScale, actualSize, codePageByteSize, isParameterEncrypted ? 0 : param.Offset, stateObj, isParameterEncrypted ? 0 : param.Size, isDataFeed);
                }
            }

            // Send encryption metadata for encrypted parameters.
            if (isParameterEncrypted)
            {
                writeParamTask = WriteEncryptionMetadata(writeParamTask, encryptedParameterInfoToWrite, stateObj);
            }

            return writeParamTask;
        }

        // This is in its own method to avoid always allocating the lambda in TDSExecuteRPCParameter
        private void TDSExecuteRPCParameterSetupWriteCompletion(SqlCommand cmd, IList<_SqlRPC> rpcArray, int timeout, bool inSchema, SqlNotificationRequest notificationRequest, TdsParserStateObject stateObj, bool isCommandProc, bool sync, TaskCompletionSource<object> completion, int startRpc, int startParam, Task writeParamTask)
        {
            AsyncHelper.ContinueTask(
                writeParamTask,
                completion,
                onSuccess: () => TdsExecuteRPC(
                    cmd,
                    rpcArray,
                    timeout,
                    inSchema,
                    notificationRequest,
                    stateObj,
                    isCommandProc,
                    sync,
                    completion,
                    startRpc,
                    startParam
                ),
                onFailure: exc => TdsExecuteRPC_OnFailure(exc, stateObj));
        }

        // This is in its own method to avoid always allocating the lambda in TDSExecuteRPCParameter
        private void TDSExecuteRPCParameterSetupFlushCompletion(TdsParserStateObject stateObj, TaskCompletionSource<object> completion, Task execFlushTask, bool taskReleaseConnectionLock)
        {
            execFlushTask.ContinueWith(tsk => ExecuteFlushTaskCallback(tsk, stateObj, completion, taskReleaseConnectionLock), TaskScheduler.Default);
        }

        private void WriteEnclaveInfo(TdsParserStateObject stateObj, byte[] enclavePackage)
        {
            //If the server supports enclave computations, write enclave info.
            if (TceVersionSupported >= TdsEnums.MIN_TCE_VERSION_WITH_ENCLAVE_SUPPORT)
            {
                if (enclavePackage != null)
                {
                    //EnclavePackage Length
                    WriteShort((short)enclavePackage.Length, stateObj);
                    stateObj.WriteByteArray(enclavePackage, enclavePackage.Length, 0);
                }
                else
                {
                    //EnclavePackage Length
                    WriteShort((short)0, stateObj);
                }
            }
        }

        private void FinalizeExecuteRPC(TdsParserStateObject stateObj)
        {
            stateObj.SniContext = SniContext.Snix_Read;
            _asyncWrite = false;
        }

        private void TdsExecuteRPC_OnFailure(Exception exc, TdsParserStateObject stateObj)
        {
            FailureCleanup(stateObj, exc);
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        private void ExecuteFlushTaskCallback(Task tsk, TdsParserStateObject stateObj, TaskCompletionSource<object> completion, bool releaseConnectionLock)
        {
            try
            {
                FinalizeExecuteRPC(stateObj);
                if (tsk.Exception != null)
                {
                    Exception exc = tsk.Exception.InnerException;

                    try
                    {
                        FailureCleanup(stateObj, tsk.Exception);
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)
                    catch (Exception e)
                    {
                        exc = e;
                    }
                    completion.SetException(exc);
                }
                else
                {
                    completion.SetResult(null);
                }
            }
            finally
            {
                if (releaseConnectionLock)
                {
                    _connHandler._parserLock.Release();
                }
            }
        }

        /// <summary>
        /// Will check the parameter name for the required @ prefix and then write the correct prefixed
        /// form and correct character length to the output buffer
        /// </summary>
        private void WriteParameterName(string rawParameterName, TdsParserStateObject stateObj, bool isAnonymous)
        {
            // paramLen
            // paramName
            if (!isAnonymous && !string.IsNullOrEmpty(rawParameterName))
            {
                int nameLength = rawParameterName.Length;
                int totalLength = nameLength;
                bool writePrefix = false;
                if (nameLength > 0)
                {
                    if (rawParameterName[0] != '@')
                    {
                        writePrefix = true;
                        totalLength += 1;
                    }
                }
                Debug.Assert(totalLength <= 0xff, "parameter name can only be 255 bytes, shouldn't get to TdsParser!");
                stateObj.WriteByte((byte)(totalLength & 0xFF));
                if (writePrefix)
                {
                    WriteString("@", 1, 0, stateObj);
                }
                WriteString(rawParameterName, nameLength, 0, stateObj);
            }
            else
            {
                stateObj.WriteByte(0);
            }
        }

        private void WriteSmiParameter(SqlParameter param, int paramIndex, bool sendDefault, TdsParserStateObject stateObj, bool isAnonymous, bool advancedTraceIsOn)
        {
            //
            // Determine Metadata
            //
            ParameterPeekAheadValue peekAhead;
            SmiParameterMetaData metaData = param.MetaDataForSmi(out peekAhead);

            //
            //  Determine value to send
            //
            object value;
            ExtendedClrTypeCode typeCode;

            // if we have an output or default param, set the value to null so we do not send it across to the server
            if (sendDefault)
            {
                // Value for TVP default is empty list, not NULL
                if (SqlDbType.Structured == metaData.SqlDbType && metaData.IsMultiValued)
                {
                    value = Array.Empty<Server.SqlDataRecord>();
                    typeCode = ExtendedClrTypeCode.IEnumerableOfSqlDataRecord;
                }
                else
                {
                    // Need to send null value for default
                    value = null;
                    typeCode = ExtendedClrTypeCode.DBNull;
                }
            }
            else if (param.Direction == ParameterDirection.Output)
            {
                bool isCLRType = param.ParameterIsSqlType;  // We have to forward the TYPE info, we need to know what type we are returning.  Once we null the parameter we will no longer be able to distinguish what type were seeing.
                param.Value = null;
                value = null;
                typeCode = ExtendedClrTypeCode.DBNull;
                param.ParameterIsSqlType = isCLRType;
            }
            else
            {
                value = param.GetCoercedValue();
                typeCode = MetaDataUtilsSmi.DetermineExtendedTypeCodeForUseWithSqlDbType(
                    metaData.SqlDbType,
                    metaData.IsMultiValued,
                    value,
                    udtType: null);
            }

            if (advancedTraceIsOn)
            {
                int sendDefaultValue = sendDefault ? 1 : 0;
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.WriteSmiParameter|ADV> {0}, Sending parameter '{1}', default flag={2}, metadata:{3}", ObjectID, param.ParameterName, sendDefaultValue, metaData.TraceString(3));
            }

            //
            // Write parameter metadata
            //
            WriteSmiParameterMetaData(metaData, sendDefault, isAnonymous, stateObj);

            //
            // Now write the value
            //
            TdsParameterSetter paramSetter = new TdsParameterSetter(stateObj, metaData);
            ValueUtilsSmi.SetCompatibleValueV200(
                                        paramSetter,
                                        0,          // ordinal.  TdsParameterSetter only handles one parameter at a time
                                        metaData,
                                        value,
                                        typeCode,
                                        param.Offset,
                                        peekAhead);
        }

        // Writes metadata portion of parameter stream from an SmiParameterMetaData object.
        private void WriteSmiParameterMetaData(SmiParameterMetaData metaData, bool sendDefault, bool isAnonymous, TdsParserStateObject stateObj)
        {
            // Determine status
            byte status = 0;
            if (ParameterDirection.Output == metaData.Direction || ParameterDirection.InputOutput == metaData.Direction)
            {
                status |= TdsEnums.RPC_PARAM_BYREF;
            }

            if (sendDefault)
            {
                status |= TdsEnums.RPC_PARAM_DEFAULT;
            }

            // Write everything out
            WriteParameterName(metaData.Name, stateObj, isAnonymous);
            stateObj.WriteByte(status);
            WriteSmiTypeInfo(metaData, stateObj);
        }

        // Write a TypeInfo stream
        // Devnote: we remap the legacy types (text, ntext, and image) to SQLBIGVARCHAR,  SQLNVARCHAR, and SQLBIGVARBINARY
        private void WriteSmiTypeInfo(SmiExtendedMetaData metaData, TdsParserStateObject stateObj)
        {
            switch (metaData.SqlDbType)
            {
                case SqlDbType.BigInt:
                    stateObj.WriteByte(TdsEnums.SQLINTN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.Binary:
                    stateObj.WriteByte(TdsEnums.SQLBIGBINARY);
                    WriteUnsignedShort(checked((ushort)metaData.MaxLength), stateObj);
                    break;
                case SqlDbType.Bit:
                    stateObj.WriteByte(TdsEnums.SQLBITN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.Char:
                    stateObj.WriteByte(TdsEnums.SQLBIGCHAR);
                    WriteUnsignedShort(checked((ushort)(metaData.MaxLength)), stateObj);
                    WriteUnsignedInt(_defaultCollation._info, stateObj); // TODO: Use metadata's collation??
                    stateObj.WriteByte(_defaultCollation._sortId);
                    break;
                case SqlDbType.DateTime:
                    stateObj.WriteByte(TdsEnums.SQLDATETIMN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.Decimal:
                    stateObj.WriteByte(TdsEnums.SQLNUMERICN);
                    stateObj.WriteByte(checked((byte)MetaType.MetaDecimal.FixedLength));   // SmiMetaData's length and actual wire format's length are different
                    stateObj.WriteByte(0 == metaData.Precision ? (byte)1 : metaData.Precision);
                    stateObj.WriteByte(metaData.Scale);
                    break;
                case SqlDbType.Float:
                    stateObj.WriteByte(TdsEnums.SQLFLTN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.Image:
                    stateObj.WriteByte(TdsEnums.SQLBIGVARBINARY);
                    WriteUnsignedShort(unchecked((ushort)SmiMetaData.UnlimitedMaxLengthIndicator), stateObj);
                    break;
                case SqlDbType.Int:
                    stateObj.WriteByte(TdsEnums.SQLINTN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.Money:
                    stateObj.WriteByte(TdsEnums.SQLMONEYN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.NChar:
                    stateObj.WriteByte(TdsEnums.SQLNCHAR);
                    WriteUnsignedShort(checked((ushort)(metaData.MaxLength * 2)), stateObj);
                    WriteUnsignedInt(_defaultCollation._info, stateObj); // TODO: Use metadata's collation??
                    stateObj.WriteByte(_defaultCollation._sortId);
                    break;
                case SqlDbType.NText:
                    stateObj.WriteByte(TdsEnums.SQLNVARCHAR);
                    WriteUnsignedShort(unchecked((ushort)SmiMetaData.UnlimitedMaxLengthIndicator), stateObj);
                    WriteUnsignedInt(_defaultCollation._info, stateObj); // TODO: Use metadata's collation??
                    stateObj.WriteByte(_defaultCollation._sortId);
                    break;
                case SqlDbType.NVarChar:
                    stateObj.WriteByte(TdsEnums.SQLNVARCHAR);
                    if (SmiMetaData.UnlimitedMaxLengthIndicator == metaData.MaxLength)
                    {
                        WriteUnsignedShort(unchecked((ushort)SmiMetaData.UnlimitedMaxLengthIndicator), stateObj);
                    }
                    else
                    {
                        WriteUnsignedShort(checked((ushort)(metaData.MaxLength * 2)), stateObj);
                    }
                    WriteUnsignedInt(_defaultCollation._info, stateObj); // TODO: Use metadata's collation??
                    stateObj.WriteByte(_defaultCollation._sortId);
                    break;
                case SqlDbType.Real:
                    stateObj.WriteByte(TdsEnums.SQLFLTN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.UniqueIdentifier:
                    stateObj.WriteByte(TdsEnums.SQLUNIQUEID);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.SmallDateTime:
                    stateObj.WriteByte(TdsEnums.SQLDATETIMN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.SmallInt:
                    stateObj.WriteByte(TdsEnums.SQLINTN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.SmallMoney:
                    stateObj.WriteByte(TdsEnums.SQLMONEYN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.Text:
                    stateObj.WriteByte(TdsEnums.SQLBIGVARCHAR);
                    WriteUnsignedShort(unchecked((ushort)SmiMetaData.UnlimitedMaxLengthIndicator), stateObj);
                    WriteUnsignedInt(_defaultCollation._info, stateObj); // TODO: Use metadata's collation??
                    stateObj.WriteByte(_defaultCollation._sortId);
                    break;
                case SqlDbType.Timestamp:
                    stateObj.WriteByte(TdsEnums.SQLBIGBINARY);
                    WriteShort(checked((int)metaData.MaxLength), stateObj);
                    break;
                case SqlDbType.TinyInt:
                    stateObj.WriteByte(TdsEnums.SQLINTN);
                    stateObj.WriteByte(checked((byte)metaData.MaxLength));
                    break;
                case SqlDbType.VarBinary:
                    stateObj.WriteByte(TdsEnums.SQLBIGVARBINARY);
                    WriteUnsignedShort(unchecked((ushort)metaData.MaxLength), stateObj);
                    break;
                case SqlDbType.VarChar:
                    stateObj.WriteByte(TdsEnums.SQLBIGVARCHAR);
                    WriteUnsignedShort(unchecked((ushort)metaData.MaxLength), stateObj);
                    WriteUnsignedInt(_defaultCollation._info, stateObj); // TODO: Use metadata's collation??
                    stateObj.WriteByte(_defaultCollation._sortId);
                    break;
                case SqlDbType.Variant:
                    stateObj.WriteByte(TdsEnums.SQLVARIANT);
                    WriteInt(checked((int)metaData.MaxLength), stateObj);
                    break;
                case SqlDbType.Xml:
                    stateObj.WriteByte(TdsEnums.SQLXMLTYPE);
                    // Is there a schema
                    if (string.IsNullOrEmpty(metaData.TypeSpecificNamePart1) && string.IsNullOrEmpty(metaData.TypeSpecificNamePart2) &&
                            string.IsNullOrEmpty(metaData.TypeSpecificNamePart3))
                    {
                        stateObj.WriteByte(0);  // schema not present
                    }
                    else
                    {
                        stateObj.WriteByte(1); // schema present
                        WriteIdentifier(metaData.TypeSpecificNamePart1, stateObj);
                        WriteIdentifier(metaData.TypeSpecificNamePart2, stateObj);
                        WriteIdentifierWithShortLength(metaData.TypeSpecificNamePart3, stateObj);
                    }
                    break;
                case SqlDbType.Udt:
                    stateObj.WriteByte(TdsEnums.SQLUDT);
                    WriteIdentifier(metaData.TypeSpecificNamePart1, stateObj);
                    WriteIdentifier(metaData.TypeSpecificNamePart2, stateObj);
                    WriteIdentifier(metaData.TypeSpecificNamePart3, stateObj);
                    break;
                case SqlDbType.Structured:
                    if (metaData.IsMultiValued)
                    {
                        WriteTvpTypeInfo(metaData, stateObj);
                    }
                    else
                    {
                        Debug.Fail("SUDTs not yet supported.");
                    }
                    break;
                case SqlDbType.Date:
                    stateObj.WriteByte(TdsEnums.SQLDATE);
                    break;
                case SqlDbType.Time:
                    stateObj.WriteByte(TdsEnums.SQLTIME);
                    stateObj.WriteByte(metaData.Scale);
                    break;
                case SqlDbType.DateTime2:
                    stateObj.WriteByte(TdsEnums.SQLDATETIME2);
                    stateObj.WriteByte(metaData.Scale);
                    break;
                case SqlDbType.DateTimeOffset:
                    stateObj.WriteByte(TdsEnums.SQLDATETIMEOFFSET);
                    stateObj.WriteByte(metaData.Scale);
                    break;
                default:
                    Debug.Fail("Unknown SqlDbType should have been caught earlier!");
                    break;
            }
        }

        private void WriteTvpTypeInfo(SmiExtendedMetaData metaData, TdsParserStateObject stateObj)
        {
            Debug.Assert(SqlDbType.Structured == metaData.SqlDbType && metaData.IsMultiValued,
                        "Invalid metadata for TVPs. Type=" + metaData.SqlDbType);
            // Type token
            stateObj.WriteByte((byte)TdsEnums.SQLTABLE);

            // 3-part name (DB, Schema, TypeName)
            WriteIdentifier(metaData.TypeSpecificNamePart1, stateObj);
            WriteIdentifier(metaData.TypeSpecificNamePart2, stateObj);
            WriteIdentifier(metaData.TypeSpecificNamePart3, stateObj);

            // TVP_COLMETADATA
            if (0 == metaData.FieldMetaData.Count)
            {
                WriteUnsignedShort((ushort)TdsEnums.TVP_NOMETADATA_TOKEN, stateObj);
            }
            else
            {
                // COUNT of columns
                WriteUnsignedShort(checked((ushort)metaData.FieldMetaData.Count), stateObj);

                // TvpColumnMetaData for each column (look for defaults in this loop
                SmiDefaultFieldsProperty defaults = (SmiDefaultFieldsProperty)metaData.ExtendedProperties[SmiPropertySelector.DefaultFields];
                for (int i = 0; i < metaData.FieldMetaData.Count; i++)
                {
                    WriteTvpColumnMetaData(metaData.FieldMetaData[i], defaults[i], stateObj);
                }

                // optional OrderUnique metadata
                WriteTvpOrderUnique(metaData, stateObj);
            }

            // END of optional metadata
            stateObj.WriteByte(TdsEnums.TVP_END_TOKEN);
        }

        // Write a single TvpColumnMetaData stream to the server
        private void WriteTvpColumnMetaData(SmiExtendedMetaData md, bool isDefault, TdsParserStateObject stateObj)
        {
            // User Type
            if (SqlDbType.Timestamp == md.SqlDbType)
            {
                WriteUnsignedInt(TdsEnums.SQLTIMESTAMP, stateObj);
            }
            else
            {
                WriteUnsignedInt(0, stateObj);
            }

            // Flags
            ushort status = TdsEnums.Nullable;
            if (isDefault)
            {
                status |= TdsEnums.TVP_DEFAULT_COLUMN;
            }
            WriteUnsignedShort(status, stateObj);

            // Type info
            WriteSmiTypeInfo(md, stateObj);

            // Column name
            // per spec, "ColName is never sent to server or client for TVP, it is required within a TVP to be zero length."
            WriteIdentifier(null, stateObj);
        }

        // temporary-results structure used only by WriteTvpOrderUnique
        //  use class to avoid List<T>'s per-struct-instantiated memory costs.
        private class TdsOrderUnique
        {
            internal short ColumnOrdinal;
            internal byte Flags;

            internal TdsOrderUnique(short ordinal, byte flags)
            {
                ColumnOrdinal = ordinal;
                Flags = flags;
            }
        }

        private void WriteTvpOrderUnique(SmiExtendedMetaData metaData, TdsParserStateObject stateObj)
        {
            // TVP_ORDER_UNIQUE token (uniqueness and sort order)

            // Merge order and unique keys into a single token stream

            SmiOrderProperty orderProperty = (SmiOrderProperty)metaData.ExtendedProperties[SmiPropertySelector.SortOrder];
            SmiUniqueKeyProperty uniqueKeyProperty = (SmiUniqueKeyProperty)metaData.ExtendedProperties[SmiPropertySelector.UniqueKey];

            // Build list from
            List<TdsOrderUnique> columnList = new List<TdsOrderUnique>(metaData.FieldMetaData.Count);
            for (int i = 0; i < metaData.FieldMetaData.Count; i++)
            {
                // Add appropriate SortOrder flag
                byte flags = 0;
                SmiOrderProperty.SmiColumnOrder columnOrder = orderProperty[i];
                if (SortOrder.Ascending == columnOrder._order)
                {
                    flags = TdsEnums.TVP_ORDERASC_FLAG;
                }
                else if (SortOrder.Descending == columnOrder._order)
                {
                    flags = TdsEnums.TVP_ORDERDESC_FLAG;
                }

                // Add unique key flag if appropriate
                if (uniqueKeyProperty[i])
                {
                    flags |= TdsEnums.TVP_UNIQUE_FLAG;
                }

                // Remember this column if any flags were set
                if (0 != flags)
                {
                    columnList.Add(new TdsOrderUnique(checked((short)(i + 1)), flags));
                }
            }

            // Write flagged columns to wire...
            if (0 < columnList.Count)
            {
                stateObj.WriteByte(TdsEnums.TVP_ORDER_UNIQUE_TOKEN);
                WriteShort(columnList.Count, stateObj);
                foreach (TdsOrderUnique column in columnList)
                {
                    WriteShort(column.ColumnOrdinal, stateObj);
                    stateObj.WriteByte(column.Flags);
                }
            }
        }

        internal Task WriteBulkCopyDone(TdsParserStateObject stateObj)
        {
            // Write DONE packet
            //
            if (!(State == TdsParserState.OpenNotLoggedIn || State == TdsParserState.OpenLoggedIn))
            {
                throw ADP.ClosedConnectionError();
            }
            stateObj.WriteByte(TdsEnums.SQLDONE);
            WriteShort(0, stateObj);
            WriteShort(0, stateObj);
            WriteInt(0, stateObj);

            stateObj.HasPendingData = true;
            stateObj._messageStatus = 0;
            return stateObj.WritePacket(TdsEnums.HARDFLUSH);
        }

        /// <summary>
        /// Loads the column encryptions keys into cache. This will read the master key info,
        /// decrypt the CEK and keep it ready for encryption.
        /// </summary>
        /// <returns></returns>
        internal void LoadColumnEncryptionKeys(TdsColumnMetadataToken metadataCollection, SqlConnection connection, SqlCommand command = null)
        {
            if (IsColumnEncryptionSupported && ShouldEncryptValuesForBulkCopy())
            {
                for (int col = 0; col < metadataCollection.Length; col++)
                {
                    if (metadataCollection[col] != null)
                    {
                        TdsColumnMetadata md = metadataCollection[col];
                        if (md.IsEncrypted)
                        {
                            SqlSecurityUtility.DecryptSymmetricKey(
                                md.CipherMetadata, connection, command,
                                isAsync: false, CancellationToken.None).GetAwaiter().GetResult();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Writes a single entry of CEK Table into TDS Stream (for bulk copy).
        /// </summary>
        /// <returns></returns>
        internal void WriteEncryptionEntries(ref SqlTceCipherInfoTable cekTable, TdsParserStateObject stateObj)
        {
            for (int i = 0; i < cekTable.Size; i++)
            {
                // Write Db ID
                WriteInt(cekTable[i].DatabaseId, stateObj);

                // Write Key ID
                WriteInt(cekTable[i].CekId, stateObj);

                // Write Key Version
                WriteInt(cekTable[i].CekVersion, stateObj);

                // Write 8 bytes of key MD Version
                WriteUnsignedLong(cekTable[i].CekMdVersion, stateObj);

                // We don't really need to send the keys
                stateObj.WriteByte(0x00);
            }
        }

        /// <summary>
        /// Writes a CEK Table (as part of  COLMETADATA token) for bulk copy.
        /// </summary>
        /// <returns></returns>
        internal void WriteCekTable(TdsColumnMetadataToken metadataCollection, TdsParserStateObject stateObj)
        {
            if (!IsColumnEncryptionSupported)
            {
                return;
            }

            // If no cek table is present, send a count of 0 for table size
            //     Note- Cek table (with 0 entries) will be present if TCE
            //     was enabled and server supports it!
            // OR if encryption was disabled in connection options
            if (metadataCollection.CekTable == null ||
                !ShouldEncryptValuesForBulkCopy())
            {
                WriteShort(0x00, stateObj);
                return;
            }

            SqlTceCipherInfoTable cekTable = metadataCollection.CekTable;
            ushort count = (ushort)cekTable.Size;

            WriteShort(count, stateObj);

            WriteEncryptionEntries(ref cekTable, stateObj);
        }

        /// <summary>
        /// Writes the UserType and TYPE_INFO values for CryptoMetadata (for bulk copy).
        /// </summary>
        /// <returns></returns>
        internal void WriteTceUserTypeAndTypeInfo(TdsTypeInfo mdPriv, TdsParserStateObject stateObj)
        {
            // Write the UserType (4 byte value)
            WriteInt(0x0, stateObj); // TODO: fix this- timestamp columns have 0x50 value here

            Debug.Assert(SqlDbType.Xml != mdPriv.DbType);
            Debug.Assert(SqlDbType.Udt != mdPriv.DbType);

            stateObj.WriteByte(mdPriv.TdsType);

            switch (mdPriv.DbType)
            {
                case SqlDbType.Decimal:
                    WriteTokenLength(mdPriv.TdsType, mdPriv.length, stateObj);
                    stateObj.WriteByte(mdPriv.precision);
                    stateObj.WriteByte(mdPriv.scale);
                    break;
                case SqlDbType.Date:
                    // Nothing more to write!
                    break;
                case SqlDbType.Time:
                case SqlDbType.DateTime2:
                case SqlDbType.DateTimeOffset:
                    stateObj.WriteByte(mdPriv.scale);
                    break;
                default:
                    WriteTokenLength(mdPriv.TdsType, mdPriv.length, stateObj);
                    if (mdPriv.MetaType.IsCharType)
                    {
                        WriteUnsignedInt(mdPriv.collation._info, stateObj);
                        stateObj.WriteByte(mdPriv.collation._sortId);
                    }
                    break;
            }
        }

        /// <summary>
        /// Writes the crypto metadata (as part of COLMETADATA token) for encrypted columns.
        /// </summary>
        /// <returns></returns>
        internal void WriteCryptoMetadata(TdsColumnMetadata md, TdsParserStateObject stateObj)
        {
            if (!IsColumnEncryptionSupported || // TCE Feature supported
                !md.IsEncrypted || // Column is not encrypted
                !ShouldEncryptValuesForBulkCopy())
            { // TCE disabled on connection string
                return;
            }

            // Write the ordinal
            WriteShort(md.CipherMetadata.CekTableOrdinal, stateObj);

            // Write UserType and TYPEINFO
            WriteTceUserTypeAndTypeInfo(md.BaseTypeInfo, stateObj);

            // Write Encryption Algo
            stateObj.WriteByte(md.CipherMetadata.CipherAlgorithmId);

            if (TdsEnums.CustomCipherAlgorithmId == md.CipherMetadata.CipherAlgorithmId)
            {
                // Write the algorithm name
                Debug.Assert(md.CipherMetadata.CipherAlgorithmName.Length < 256);
                stateObj.WriteByte((byte)md.CipherMetadata.CipherAlgorithmName.Length);
                WriteString(md.CipherMetadata.CipherAlgorithmName, stateObj);
            }

            // Write Encryption Algo Type
            stateObj.WriteByte(md.CipherMetadata.EncryptionType);

            // Write Normalization Version
            stateObj.WriteByte(md.CipherMetadata.NormalizationRuleVersion);
        }

        internal void WriteBulkCopyMetaData(TdsColumnMetadataToken metadataCollection, int count, TdsParserStateObject stateObj)
        {
            if (!(State == TdsParserState.OpenNotLoggedIn || State == TdsParserState.OpenLoggedIn))
            {
                throw ADP.ClosedConnectionError();
            }

            stateObj.WriteByte(TdsEnums.SQLCOLMETADATA);
            WriteShort(count, stateObj);

            // Write CEK table - 0 count
            WriteCekTable(metadataCollection, stateObj);

            for (int i = 0; i < metadataCollection.Length; i++)
            {
                if (metadataCollection[i] != null)
                {
                    TdsColumnMetadata md = metadataCollection[i];

                    // Write the four-byte user type identifier.
                        WriteInt(0x0, stateObj);

                    // Write the flags
                    ushort flags;
                    flags = (ushort)(md.Updatability << 2);
                    flags |= md.IsNullable ? TdsEnums.Nullable : (ushort)0;
                    flags |= md.IsIdentity ? TdsEnums.Identity : (ushort)0;

                    // Write the next byte of flags
                    if (IsColumnEncryptionSupported)
                    { // TCE Supported
                        if (ShouldEncryptValuesForBulkCopy())
                        { // TCE enabled on connection options
                            flags |= (UInt16)(md.IsEncrypted ? (UInt16)(TdsEnums.IsEncrypted << 8) : (UInt16)0);
                        }
                    }

                    WriteShort(flags, stateObj); // write the flags

                    // todo:
                    // for xml WriteTokenLength results in a no-op
                    // discuss ...
                    // xml datatype does not have token length in its metadata. So it should be a noop.

                    switch (md.DbType)
                    {
                        case SqlDbType.Decimal:
                            stateObj.WriteByte(md.TdsType);
                            WriteTokenLength(md.TdsType, md.length, stateObj);
                            stateObj.WriteByte(md.precision);
                            stateObj.WriteByte(md.scale);
                            break;
                        case SqlDbType.Xml:
                            // TODO: This doesn't look right. Needs fixing.
                            stateObj.WriteByteArray(s_xmlMetadataSubstituteSequence, s_xmlMetadataSubstituteSequence.Length, 0);
                            break;
                        case SqlDbType.Udt:
                            stateObj.WriteByte(TdsEnums.SQLBIGVARBINARY);
                            WriteTokenLength(TdsEnums.SQLBIGVARBINARY, md.length, stateObj);
                            break;
                        case SqlDbType.Date:
                            stateObj.WriteByte(md.TdsType);
                            break;
                        case SqlDbType.Time:
                        case SqlDbType.DateTime2:
                        case SqlDbType.DateTimeOffset:
                            stateObj.WriteByte(md.TdsType);
                            stateObj.WriteByte(md.scale);
                            break;
                        case SqlDbTypeExtensions.Json:
                            stateObj.WriteByteArray(s_jsonMetadataSubstituteSequence, s_jsonMetadataSubstituteSequence.Length, 0);
                            break;
                        case SqlDbTypeExtensions.Vector:
                            stateObj.WriteByte(md.TdsType);
                            WriteTokenLength(md.TdsType, md.length, stateObj);
                            stateObj.WriteByte(md.scale);
                            break;
                        default:
                            stateObj.WriteByte(md.TdsType);
                            WriteTokenLength(md.TdsType, md.length, stateObj);
                            if (md.MetaType.IsCharType)
                            {
                                WriteUnsignedInt(md.collation._info, stateObj);
                                stateObj.WriteByte(md.collation._sortId);
                            }
                            break;
                    }

                    if (md.MetaType.IsLong && !md.MetaType.IsPlp)
                    {
                        WriteShort(md.TableName.Length, stateObj);
                        WriteString(md.TableName, stateObj);
                    }

                    WriteCryptoMetadata(md, stateObj);

                    stateObj.WriteByte((byte)md.column.Length);
                    WriteString(md.column, stateObj);
                }
            } // end for loop
        }

        /// <summary>
        /// Determines if a column value should be encrypted when using BulkCopy (based on connectionstring setting).
        /// </summary>
        /// <returns></returns>
        internal bool ShouldEncryptValuesForBulkCopy()
        {
            if (_connHandler != null &&
                _connHandler.ConnectionOptions != null &&
                SqlConnectionColumnEncryptionSetting.Enabled == _connHandler.ConnectionOptions.ColumnEncryptionSetting)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Encrypts a column value (for SqlBulkCopy)
        /// </summary>
        /// <returns></returns>
        internal object EncryptColumnValue(object value, TdsTypeInfo metadata, string column, TdsParserStateObject stateObj, bool isDataFeed, bool isSqlType)
        {
            Debug.Assert(IsColumnEncryptionSupported, "Server doesn't support encryption, yet we received encryption metadata");
            Debug.Assert(ShouldEncryptValuesForBulkCopy(), "Encryption attempted when not requested");

            if (isDataFeed)
            { // can't encrypt a stream column
                SQL.StreamNotSupportOnEncryptedColumn(column);
            }

            int actualLengthInBytes;
            switch (metadata.BaseTypeInfo.MetaType.NullableType)
            {
                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLIMAGE:
                    // For some datatypes, engine does truncation before storing the value. (For example, when
                    // trying to insert a varbinary(7000) into a varbinary(3000) column). Since we encrypt the
                    // column values, engine has no way to tell the size of the plaintext datatype. Therefore,
                    // we truncate the values based on target column sizes here before encrypting them. This
                    // truncation is only needed if we exceed the max column length or if the target column is
                    // not a blob type (eg. varbinary(max)). The actual work of truncating the column happens
                    // when we normalize and serialize the data buffers. The serialization routine expects us
                    // to report the size of data to be copied out (for serialization). If we underreport the
                    // size, truncation will happen for us!
                    actualLengthInBytes = (isSqlType) ? ((SqlBinary)value).Length : GetBinaryLength(value);
                    if (metadata.BaseTypeInfo.length > 0 &&
                        actualLengthInBytes > metadata.BaseTypeInfo.length)
                    {
                        // see comments above
                        actualLengthInBytes = metadata.BaseTypeInfo.length;
                    }
                    break;

                case TdsEnums.SQLUNIQUEID:
                    actualLengthInBytes = GUID_SIZE;   // that's a constant for guid
                    break;
                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    if (_defaultEncoding == null)
                    {
                        ThrowUnsupportedCollationEncountered(null); // stateObject only when reading
                    }

                    string stringValue = (isSqlType) ? ((SqlString)value).Value : (string)value;
                    actualLengthInBytes = _defaultEncoding.GetByteCount(stringValue);

                    // If the string length is > max length, then use the max length (see comments above)
                    if (metadata.BaseTypeInfo.length > 0 &&
                        actualLengthInBytes > metadata.BaseTypeInfo.length)
                    {
                        actualLengthInBytes = metadata.BaseTypeInfo.length; // this ensure truncation!
                    }

                    break;
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                    actualLengthInBytes = ((isSqlType) ? ((SqlString)value).Value.Length : ((string)value).Length) * 2;

                    if (metadata.BaseTypeInfo.length > 0 &&
                        actualLengthInBytes > metadata.BaseTypeInfo.length)
                    { // see comments above
                        actualLengthInBytes = metadata.BaseTypeInfo.length;
                    }

                    break;

                default:
                    actualLengthInBytes = metadata.BaseTypeInfo.length;
                    break;
            }

            byte[] serializedValue;
            if (isSqlType)
            {
                // SqlType
                serializedValue = SerializeUnencryptedSqlValue(value,
                                            metadata.BaseTypeInfo.MetaType,
                                            actualLengthInBytes,
                                            offset: 0,
                                            normalizationVersion: metadata.CipherMetadata.NormalizationRuleVersion,
                                            stateObj: stateObj);
            }
            else
            {
                serializedValue = SerializeUnencryptedValue(value,
                                            metadata.BaseTypeInfo.MetaType,
                                            metadata.BaseTypeInfo.scale,
                                            actualLengthInBytes,
                                            offset: 0,
                                            isDataFeed: isDataFeed,
                                            normalizationVersion: metadata.CipherMetadata.NormalizationRuleVersion,
                                            stateObj: stateObj);
            }

            Debug.Assert(serializedValue != null, "serializedValue should not be null in TdsExecuteRPC.");
            return SqlSecurityUtility.EncryptWithKey(
                    serializedValue,
                    metadata.CipherMetadata,
                    _connHandler.Connection,
                    null);
        }

        internal Task WriteBulkCopyValue(object value, TdsTypeInfo metadata, TdsParserStateObject stateObj, bool isSqlType, bool isDataFeed, bool isNull)
        {
            Debug.Assert(!isSqlType || value is INullable, "isSqlType is true, but value can not be type cast to an INullable");
            Debug.Assert(!isDataFeed ^ value is DataFeed, "Incorrect value for isDataFeed");

            Encoding saveEncoding = _defaultEncoding;
            SqlCollation saveCollation = _defaultCollation;
            int saveCodePage = _defaultCodePage;
            int saveLCID = _defaultLCID;
            Task resultTask = null;
            Task internalWriteTask = null;

            if (!(State == TdsParserState.OpenNotLoggedIn || State == TdsParserState.OpenLoggedIn))
            {
                throw ADP.ClosedConnectionError();
            }
            try
            {
                if (metadata.Encoding != null)
                {
                    _defaultEncoding = metadata.Encoding;
                }
                if (metadata.collation != null)
                {
                    // Replace encoding if it is UTF8
                    if (metadata.collation.IsUTF8)
                    {
                        _defaultEncoding = s_utf8EncodingWithoutBom;
                    }

                    _defaultCollation = metadata.collation;
                    _defaultLCID = _defaultCollation.LCID;
                }
                _defaultCodePage = metadata.CodePage;

                MetaType metatype = metadata.MetaType;
                int ccb = 0;
                int ccbStringBytes = 0;

                if (isNull)
                {
                    // For UDT, remember we treat as binary even though it is a PLP
                    if (metatype.IsPlp && (metatype.NullableType != TdsEnums.SQLUDT || metatype.IsLong))
                    {
                        WriteLong(unchecked((long)TdsEnums.SQL_PLP_NULL), stateObj);
                    }
                    else if (!metatype.IsFixed && !metatype.IsLong && !metatype.IsVarTime)
                    {
                        WriteShort(TdsEnums.VARNULL, stateObj);
                    }
                    else
                    {
                        stateObj.WriteByte(TdsEnums.FIXEDNULL);
                    }
                    return resultTask;
                }

                if (!isDataFeed)
                {
                    switch (metatype.NullableType)
                    {
                        case TdsEnums.SQLBIGBINARY:
                        case TdsEnums.SQLBIGVARBINARY:
                        case TdsEnums.SQLIMAGE:
                        case TdsEnums.SQLUDT:
                        case TdsEnums.SQLVECTOR:
                            ccb = (isSqlType) ? ((SqlBinary)value).Length : GetBinaryLength(value);
                            break;
                        case TdsEnums.SQLUNIQUEID:
                            ccb = GUID_SIZE;
                            break;
                        case TdsEnums.SQLBIGCHAR:
                        case TdsEnums.SQLBIGVARCHAR:
                        case TdsEnums.SQLTEXT:
                            if (_defaultEncoding == null)
                            {
                                ThrowUnsupportedCollationEncountered(null); // stateObject only when reading
                            }

                            string stringValue = null;
                            if (isSqlType)
                            {
                                stringValue = ((SqlString)value).Value;
                            }
                            else
                            {
                                stringValue = (string)value;
                            }

                            ccb = stringValue.Length;
                            ccbStringBytes = _defaultEncoding.GetByteCount(stringValue);
                            break;
                        case TdsEnums.SQLNCHAR:
                        case TdsEnums.SQLNVARCHAR:
                        case TdsEnums.SQLNTEXT:
                            ccb = ((isSqlType) ? ((SqlString)value).Value.Length : ((string)value).Length) * 2;
                            break;
                        case TdsEnums.SQLXMLTYPE:
                            // Value here could be string or XmlReader
                            if (value is XmlReader xmlReader)
                            {
                                value = MetaType.GetStringFromXml(xmlReader);
                            }
                            ccb = ((isSqlType) ? ((SqlString)value).Value.Length : ((string)value).Length) * 2;
                            break;
                        case TdsEnums.SQLJSON:
                            string strval = (isSqlType) ? ((SqlString)value).Value : (string)value;
                            ccb = isSqlType ? strval.Length : strval.Length * 2;
                            ccbStringBytes = Encoding.UTF8.GetByteCount(strval);
                            break;
                        default:
                            ccb = metadata.length;
                            break;
                    }
                }
                else
                {
                    Debug.Assert(metatype.IsLong &&
                        ((metatype.SqlDbType == SqlDbType.VarBinary && value is StreamDataFeed) ||
                         ((metatype.SqlDbType == SqlDbType.VarChar || metatype.SqlDbType == SqlDbType.NVarChar || metatype.SqlDbType == SqlDbTypeExtensions.Json) && value is TextDataFeed) ||
                         (metatype.SqlDbType == SqlDbType.Xml && value is XmlDataFeed)),
                   "Stream data feed should only be assigned to VarBinary(max), Text data feed should only be assigned to [N]VarChar(max) or json, Xml data feed should only be assigned to XML(max)");
                }


                // Expected the text length in data stream for bulk copy of text, ntext, or image data.
                //
                if (metatype.IsLong)
                {
                    switch (metatype.SqlDbType)
                    {
                        case SqlDbType.Text:
                        case SqlDbType.NText:
                        case SqlDbType.Image:
                            stateObj.WriteByteArray(s_longDataHeader, s_longDataHeader.Length, 0);
                            WriteTokenLength(metadata.TdsType, ccbStringBytes == 0 ? ccb : ccbStringBytes, stateObj);
                            break;

                        case SqlDbType.VarChar:
                        case SqlDbType.NVarChar:
                        case SqlDbType.VarBinary:
                        case SqlDbType.Xml:
                        case SqlDbType.Udt:
                        case SqlDbTypeExtensions.Json:
                            // plp data
                            WriteUnsignedLong(TdsEnums.SQL_PLP_UNKNOWNLEN, stateObj);
                            break;
                    }
                }
                else
                {
                    WriteTokenLength(metadata.TdsType, ccbStringBytes == 0 ? ccb : ccbStringBytes, stateObj);
                }

                if (isSqlType)
                {
                    internalWriteTask = WriteSqlValue(value, metatype, ccb, ccbStringBytes, 0, stateObj);
                }
                else if (metatype.SqlDbType != SqlDbType.Udt || metatype.IsLong)
                {
                    internalWriteTask = WriteValue(value, metatype, metadata.scale, ccb, ccbStringBytes, 0, stateObj, metadata.length, isDataFeed);
                    if ((internalWriteTask == null) && (_asyncWrite))
                    {
                        internalWriteTask = stateObj.WaitForAccumulatedWrites();
                    }
                    Debug.Assert(_asyncWrite || stateObj.WaitForAccumulatedWrites() == null, "Should not have accumulated writes when writing sync");
                }
                else
                {
                    WriteShort(ccb, stateObj);
                    internalWriteTask = stateObj.WriteByteArray((byte[])value, ccb, 0);
                }

#if DEBUG
                //In DEBUG mode, when SetAlwaysTaskOnWrite is true, we create a task. Allows us to verify async execution paths.
                if (_asyncWrite && internalWriteTask == null && SqlBulkCopy.SetAlwaysTaskOnWrite == true)
                {
                    internalWriteTask = Task.FromResult<object>(null);
                }
#endif
                if (internalWriteTask != null)
                { //i.e. the write was async.
                    resultTask = WriteBulkCopyValueSetupContinuation(internalWriteTask, saveEncoding, saveCollation, saveCodePage, saveLCID);
                }
            }
            finally
            {
                if (internalWriteTask == null)
                {
                    _defaultEncoding = saveEncoding;
                    _defaultCollation = saveCollation;
                    _defaultCodePage = saveCodePage;
                    _defaultLCID = saveLCID;
                }
            }
            return resultTask;
        }

        // This is in its own method to avoid always allocating the lambda in WriteBulkCopyValue
        private Task WriteBulkCopyValueSetupContinuation(Task internalWriteTask, Encoding saveEncoding, SqlCollation saveCollation, int saveCodePage, int saveLCID)
        {
            return internalWriteTask.ContinueWith<Task>(t =>
            {
                _defaultEncoding = saveEncoding;
                _defaultCollation = saveCollation;
                _defaultCodePage = saveCodePage;
                _defaultLCID = saveLCID;
                return t;
            }, TaskScheduler.Default).Unwrap();
        }

        // Write mars header data, not including the mars header length
        private void WriteMarsHeaderData(TdsParserStateObject stateObj, SqlInternalTransaction transaction)
        {
            // We may need to update the mars header length if mars header is changed in the future
            WriteShort(TdsEnums.HEADERTYPE_MARS, stateObj);

            if (transaction != null && SqlInternalTransaction.NullTransactionId != transaction.TransactionId)
            {
                WriteLong(transaction.TransactionId, stateObj);
                WriteInt(stateObj.IncrementAndObtainOpenResultCount(transaction), stateObj);
            }
            else
            {
                // If no transaction, send over retained transaction descriptor (empty if none retained)
                WriteLong(_retainedTransactionId, stateObj);
                WriteInt(stateObj.IncrementAndObtainOpenResultCount(null), stateObj);
            }
        }

        private int GetNotificationHeaderSize(SqlNotificationRequest notificationRequest)
        {
            if (notificationRequest != null)
            {
                string callbackId = notificationRequest.UserData;
                string service = notificationRequest.Options;
                int timeout = notificationRequest.Timeout;

                if (callbackId == null)
                {
                    throw ADP.ArgumentNull(nameof(callbackId));
                }
                else if (ushort.MaxValue < callbackId.Length)
                {
                    throw ADP.ArgumentOutOfRange(nameof(callbackId));
                }

                if (service == null)
                {
                    throw ADP.ArgumentNull(nameof(service));
                }
                else if (ushort.MaxValue < service.Length)
                {
                    throw ADP.ArgumentOutOfRange(nameof(service));
                }

                if (-1 > timeout)
                {
                    throw ADP.ArgumentOutOfRange(nameof(timeout));
                }

                // Header Length (uint) (included in size) (already written to output buffer)
                // Header Type (ushort)
                // NotifyID Length (ushort)
                // NotifyID UnicodeStream (unicode text)
                // SSBDeployment Length (ushort)
                // SSBDeployment UnicodeStream (unicode text)
                // Timeout (uint) -- optional
                // WEBDATA 102263: Don't send timeout value if it is 0

                int headerLength = 4 + 2 + 2 + (callbackId.Length * 2) + 2 + (service.Length * 2);
                if (timeout > 0)
                {
                    headerLength += 4;
                }

                return headerLength;
            }
            else
            {
                return 0;
            }
        }

        // Write query notificaiton header data, not including the notificaiton header length
        private void WriteQueryNotificationHeaderData(SqlNotificationRequest notificationRequest, TdsParserStateObject stateObj)
        {
            // We may need to update the notification header length if the header is changed in the future

            Debug.Assert(notificationRequest != null, "notificationRequest is null");

            string callbackId = notificationRequest.UserData;
            string service = notificationRequest.Options;
            int timeout = notificationRequest.Timeout;

            // we did verification in GetNotificationHeaderSize, so just assert here.
            Debug.Assert(callbackId != null, "CallbackId is null");
            Debug.Assert(ushort.MaxValue >= callbackId.Length, "CallbackId length is out of range");
            Debug.Assert(service != null, "Service is null");
            Debug.Assert(ushort.MaxValue >= service.Length, "Service length is out of range");
            Debug.Assert(-1 <= timeout, "Timeout");

            SqlClientEventSource.Log.TryNotificationTraceEvent("<sc.TdsParser.WriteQueryNotificationHeader|DEP> NotificationRequest: userData: '{0}', options: '{1}', timeout: '{2}'", notificationRequest.UserData, notificationRequest.Options, notificationRequest.Timeout);
            WriteShort(TdsEnums.HEADERTYPE_QNOTIFICATION, stateObj);      // Query notifications Type

            WriteShort(callbackId.Length * 2, stateObj); // Length in bytes
            WriteString(callbackId, stateObj);

            WriteShort(service.Length * 2, stateObj); // Length in bytes
            WriteString(service, stateObj);
            if (timeout > 0)
            {
                WriteInt(timeout, stateObj);
            }
        }

        // Write the trace header data, not including the trace header length
        private void WriteTraceHeaderData(TdsParserStateObject stateObj)
        {
            Debug.Assert(this.IncludeTraceHeader, "WriteTraceHeaderData can only be called on a 2012 or higher version server and bid trace with the control bit are on");

            // We may need to update the trace header length if trace header is changed in the future

            ActivityCorrelator.ActivityId actId = ActivityCorrelator.Current;

            WriteShort(TdsEnums.HEADERTYPE_TRACE, stateObj);      // Trace Header Type

            stateObj.WriteByteArray(actId.Id.ToByteArray(), GUID_SIZE, 0); // Id (Guid)
            WriteUnsignedInt(actId.Sequence, stateObj); // sequence number

            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.WriteTraceHeaderData|INFO> ActivityID {0}", actId);
        }

        private void WriteRPCBatchHeaders(TdsParserStateObject stateObj, SqlNotificationRequest notificationRequest)
        {
            /* Header:
               TotalLength  - DWORD  - including all headers and lengths, including itself
               Each Data Session:
               {
                     HeaderLength - DWORD  - including all header length fields, including itself
                     HeaderType   - USHORT
                     HeaderData
               }
            */

            int notificationHeaderSize = GetNotificationHeaderSize(notificationRequest);

            const int MarsHeaderSize = 18; // 4 + 2 + 8 + 4

            // Header Length (DWORD)
            // Header Type (ushort)
            // Trace Data Guid
            // Trace Data Sequence Number (uint)
            const int TraceHeaderSize = 26;  // 4 + 2 + sizeof(Guid) + sizeof(uint);

            // TotalLength  - DWORD  - including all headers and lengths, including itself
            int totalHeaderLength = IncludeTraceHeader ? (4 + MarsHeaderSize + notificationHeaderSize + TraceHeaderSize) : (4 + MarsHeaderSize + notificationHeaderSize);
            Debug.Assert(stateObj._outBytesUsed == stateObj._outputHeaderLen, "Output bytes written before total header length");
            // Write total header length
            WriteInt(totalHeaderLength, stateObj);

            // Write MARS header length and data
            WriteInt(MarsHeaderSize, stateObj);
            WriteMarsHeaderData(stateObj, CurrentTransaction);

            if (notificationHeaderSize != 0)
            {
                // Write notification header length and data
                // MS-TDS 2.2.5.3.1: https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-tds/e168d373-a7b7-41aa-b6ca-25985466a7e0
                WriteInt(notificationHeaderSize, stateObj);
                WriteQueryNotificationHeaderData(notificationRequest, stateObj);
            }

            if (IncludeTraceHeader)
            {
                // Write trace header length and data
                // MS-TDS 2.2.5.3.3: https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-tds/6e9f106b-df6e-4cbe-a6eb-45ceb10c63be
                WriteInt(TraceHeaderSize, stateObj);
                WriteTraceHeaderData(stateObj);
            }
        }


        //
        // Reverse function of GetTokenLength
        //
        private void WriteTokenLength(byte token, int length, TdsParserStateObject stateObj)
        {
            int tokenLength = 0;

            Debug.Assert(token != 0, "0 length token!");

            // For Plp fields, this should only be used when writing to metadata header.
            // For actual data length, WriteDataLength should be used.
            // For Xml fields, there is no token length field. For MAX fields it is 0xffff.
            if (TdsEnums.SQLUDT == token)
            {
                tokenLength = 8;
            }
            else if (token == TdsEnums.SQLXMLTYPE)
            {
                tokenLength = 8;
            }
            else if (token == TdsEnums.SQLVECTOR)
            {
                tokenLength = 2;
                WriteShort(length, stateObj);
                return;
            }

            if (tokenLength == 0)
            {
                switch (token & TdsEnums.SQLLenMask)
                {
                    case TdsEnums.SQLFixedLen:
                        Debug.Assert(length == 0x01 << ((token & 0x0c) >> 2), "length does not match encoded length in token");
                        tokenLength = 0;
                        break;

                    case TdsEnums.SQLZeroLen:
                        tokenLength = 0;
                        break;

                    case TdsEnums.SQLVarLen:
                    case TdsEnums.SQLVarCnt:
                        if (0 != (token & 0x80))
                        {
                            tokenLength = 2;
                        }
                        else if (0 == (token & 0x0c))
                        {
                            // UNDONE: This should be uint
                            tokenLength = 4;
                        }
                        else
                        {
                            tokenLength = 1;
                        }

                        break;

                    default:
                        Debug.Fail("Unknown token length!");
                        break;
                }

                switch (tokenLength)
                {
                    case 1:
                        stateObj.WriteByte((byte)length);
                        break;

                    case 2:
                        WriteShort(length, stateObj);
                        break;

                    case 4:
                        WriteInt(length, stateObj);
                        break;

                    case 8:
                        // In the metadata case we write 0xffff for partial length prefixed types.
                        //  For actual data length preceding data, WriteDataLength should be used.
                        WriteShort(TdsEnums.SQL_USHORTVARMAXLEN, stateObj);
                        break;
                } // end switch
            }
        }

        // Returns true if BOM byte mark is needed for an XML value
        private bool IsBOMNeeded(MetaType type, object value)
        {
            if (type.NullableType == TdsEnums.SQLXMLTYPE)
            {
                Type currentType = value.GetType();

                if (currentType == typeof(SqlString))
                {
                    if (!((SqlString)value).IsNull && ((((SqlString)value).Value).Length > 0))
                    {
                        if ((((SqlString)value).Value[0] & 0xff) != 0xff)
                        {
                            return true;
                        }
                    }
                }
                else if ((currentType == typeof(string)) && (((String)value).Length > 0))
                {
                    if ((value != null) && (((string)value)[0] & 0xff) != 0xff)
                    {
                        return true;
                    }
                }
                else if (currentType == typeof(SqlXml))
                {
                    if (!((SqlXml)value).IsNull)
                    {
                        return true;
                    }
                }
                else if (currentType == typeof(XmlDataFeed))
                {
                    return true;             // Values will eventually converted to unicode string here
                }
            }
            return false;
        }

        private Task GetTerminationTask(Task unterminatedWriteTask, object value, MetaType type, int actualLength, TdsParserStateObject stateObj, bool isDataFeed)
        {
            if (type.IsPlp && ((actualLength > 0) || isDataFeed))
            {
                if (unterminatedWriteTask == null)
                {
                    WriteInt(0, stateObj);
                    return null;
                }
                else
                {
                    return AsyncHelper.CreateContinuationTaskWithState(
                        unterminatedWriteTask,
                        state1: this,
                        state2: stateObj,
                        onSuccess: static (parser, state) => parser.WriteInt(0, state));
                }
            }
            else
            {
                return unterminatedWriteTask;
            }
        }


        private Task WriteSqlValue(object value, MetaType type, int actualLength, int codePageByteSize, int offset, TdsParserStateObject stateObj)
        {
            return GetTerminationTask(
                WriteUnterminatedSqlValue(value, type, actualLength, codePageByteSize, offset, stateObj),
                value, type, actualLength, stateObj, false);
        }

        // For MAX types, this method can only write everything in one big chunk. If multiple
        // chunk writes needed, please use WritePlpBytes/WritePlpChars
        private Task WriteUnterminatedSqlValue(object value, MetaType type, int actualLength, int codePageByteSize, int offset, TdsParserStateObject stateObj)
        {
            Debug.Assert(((type.NullableType == TdsEnums.SQLXMLTYPE) ||
                   (value is INullable && !((INullable)value).IsNull)),
                   "unexpected null SqlType!");

            // parameters are always sent over as BIG or N types
            switch (type.NullableType)
            {
                case TdsEnums.SQLFLTN:
                    if (type.FixedLength == 4)
                    {
                        WriteFloat(((SqlSingle)value).Value, stateObj);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "Invalid length for SqlDouble type!");
                        WriteDouble(((SqlDouble)value).Value, stateObj);
                    }

                    break;

                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLIMAGE:
                    {
                        if (type.IsPlp)
                        {
                            WriteInt(actualLength, stateObj);               // chunk length
                        }

                        if (value is SqlBinary sqlBinary)
                        {
                            return stateObj.WriteByteArray(sqlBinary.Value, actualLength, offset, canAccumulate: false);
                        }
                        else
                        {
                            Debug.Assert(value is SqlBytes);
                            return stateObj.WriteByteArray(((SqlBytes)value).Value, actualLength, offset, canAccumulate: false);
                        }
                    }

                case TdsEnums.SQLUNIQUEID:
                    {
                        Debug.Assert(actualLength == 16, "Invalid length for guid type in com+ object");
                        if (value is Guid guid)
                        {
                            WriteGuid(in guid, stateObj);
                        }
                        else
                        {
                            SqlGuid sqlGuid = (SqlGuid)value;
                            WriteGuid(in sqlGuid, stateObj);
                        }
                        break;
                    }

                case TdsEnums.SQLBITN:
                    {
                        Debug.Assert(type.FixedLength == 1, "Invalid length for SqlBoolean type");
                        if (((SqlBoolean)value).Value == true)
                        {
                            stateObj.WriteByte(1);
                        }
                        else
                        {
                            stateObj.WriteByte(0);
                        }

                        break;
                    }

                case TdsEnums.SQLINTN:
                    if (type.FixedLength == 1)
                    {
                        stateObj.WriteByte(((SqlByte)value).Value);
                    }
                    else if (type.FixedLength == 2)
                    {
                        WriteShort(((SqlInt16)value).Value, stateObj);
                    }
                    else if (type.FixedLength == 4)
                    {
                        WriteInt(((SqlInt32)value).Value, stateObj);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "invalid length for SqlIntN type:  " + type.FixedLength.ToString(CultureInfo.InvariantCulture));
                        WriteLong(((SqlInt64)value).Value, stateObj);
                    }

                    break;

                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    if (type.IsPlp)
                    {
                        WriteInt(codePageByteSize, stateObj);               // chunk length
                    }
                    if (value is SqlChars sqlCharsEnc)
                    {
                        string sch = new string(sqlCharsEnc.Value);

                        return WriteEncodingChar(sch, actualLength, offset, _defaultEncoding, stateObj, canAccumulate: false);
                    }
                    else
                    {
                        Debug.Assert(value is SqlString);
                        return WriteEncodingChar(((SqlString)value).Value, actualLength, offset, _defaultEncoding, stateObj, canAccumulate: false);
                    }


                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                case TdsEnums.SQLXMLTYPE:
                case TdsEnums.SQLJSON:

                    if (type.IsPlp)
                    {
                        if (type.NullableType == TdsEnums.SQLJSON)
                        {
                            // TODO : Performance and BOM check. For more details see https://github.com/dotnet/SqlClient/issues/2852
                            byte[] jsonAsBytes = Encoding.UTF8.GetBytes(value.ToString());
                            WriteInt(jsonAsBytes.Length, stateObj);
                            return stateObj.WriteByteArray(jsonAsBytes, jsonAsBytes.Length, 0, canAccumulate: false);
                        }
                        else if (IsBOMNeeded(type, value))
                        {
                            WriteInt(actualLength + 2, stateObj);               // chunk length
                            WriteShort(TdsEnums.XMLUNICODEBOM, stateObj);
                        }
                        else
                        {
                            WriteInt(actualLength, stateObj);               // chunk length
                        }
                    }

                    // convert to cchars instead of cbytes
                    // Xml type is already converted to string through GetCoercedValue
                    if (actualLength != 0)
                    {
                        actualLength >>= 1;
                    }

                    if (value is SqlChars sqlCharsArr)
                    {
                        return WriteCharArray(sqlCharsArr.Value, actualLength, offset, stateObj, canAccumulate: false);
                    }
                    else
                    {
                        Debug.Assert(value is SqlString);
                        return WriteString(((SqlString)value).Value, actualLength, offset, stateObj, canAccumulate: false);
                    }

                case TdsEnums.SQLNUMERICN:
                    Debug.Assert(type.FixedLength <= 17, "Decimal length cannot be greater than 17 bytes");
                    WriteSqlDecimal((SqlDecimal)value, stateObj);
                    break;

                case TdsEnums.SQLDATETIMN:
                    SqlDateTime dt = (SqlDateTime)value;

                    if (type.FixedLength == 4)
                    {
                        if (0 > dt.DayTicks || dt.DayTicks > ushort.MaxValue)
                        {
                            throw SQL.SmallDateTimeOverflow(dt.ToString());
                        }

                        WriteShort(dt.DayTicks, stateObj);
                        WriteShort(dt.TimeTicks / SqlDateTime.SQLTicksPerMinute, stateObj);
                    }
                    else
                    {
                        WriteInt(dt.DayTicks, stateObj);
                        WriteInt(dt.TimeTicks, stateObj);
                    }

                    break;

                case TdsEnums.SQLMONEYN:
                    {
                        WriteSqlMoney((SqlMoney)value, type.FixedLength, stateObj);
                        break;
                    }

                case TdsEnums.SQLUDT:
                    Debug.Fail("Called WriteSqlValue on UDT param.Should have already been handled");
                    throw SQL.UDTUnexpectedResult(value.GetType().AssemblyQualifiedName);

                default:
                    Debug.Fail("Unknown TdsType!" + type.NullableType.ToString("x2", (IFormatProvider)null));
                    break;
            } // switch
              // return point for accumulated writes, note: non-accumulated writes returned from their case statements
            return null;
        }

        private sealed class TdsOutputStream : Stream
        {
            private TdsParser _parser;
            private TdsParserStateObject _stateObj;
            private byte[] _preambleToStrip;

            public TdsOutputStream(TdsParser parser, TdsParserStateObject stateObj, byte[] preambleToStrip)
            {
                _parser = parser;
                _stateObj = stateObj;
                _preambleToStrip = preambleToStrip;
            }

            public override bool CanRead
            {
                get { return false; }
            }

            public override bool CanSeek
            {
                get { return false; }
            }

            public override bool CanWrite
            {
                get { return true; }
            }

            public override void Flush()
            {
                // NOOP
            }

            public override long Length
            {
                get { throw new NotSupportedException(); }
            }

            public override long Position
            {
                get
                {
                    throw new NotSupportedException();
                }
                set
                {
                    throw new NotSupportedException();
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            private void StripPreamble(byte[] buffer, ref int offset, ref int count)
            {
                if (_preambleToStrip != null && count >= _preambleToStrip.Length)
                {
                    for (int idx = 0; idx < _preambleToStrip.Length; idx++)
                    {
                        if (_preambleToStrip[idx] != buffer[idx])
                        {
                            _preambleToStrip = null;
                            return;
                        }
                    }

                    offset += _preambleToStrip.Length;
                    count -= _preambleToStrip.Length;
                }
                _preambleToStrip = null;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                Debug.Assert(!_parser._asyncWrite);
                ValidateWriteParameters(buffer, offset, count);

                StripPreamble(buffer, ref offset, ref count);

                if (count > 0)
                {
                    _parser.WriteInt(count, _stateObj); // write length of chunk
                    _stateObj.WriteByteArray(buffer, count, offset);
                }
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Debug.Assert(_parser._asyncWrite);
                ValidateWriteParameters(buffer, offset, count);

                StripPreamble(buffer, ref offset, ref count);

                Task task = null;
                if (count > 0)
                {
                    _parser.WriteInt(count, _stateObj); // write length of chunk
                    task = _stateObj.WriteByteArray(buffer, count, offset, canAccumulate: false);
                }

                return task ?? Task.CompletedTask;
                // @TODO: CER Exception Handling was removed here (see GH#3581)
            }

            internal static void ValidateWriteParameters(byte[] buffer, int offset, int count)
            {
                if (buffer == null)
                {
                    throw ADP.ArgumentNull(nameof(buffer));
                }
                if (offset < 0)
                {
                    throw ADP.ArgumentOutOfRange(nameof(offset));
                }
                if (count < 0)
                {
                    throw ADP.ArgumentOutOfRange(nameof(count));
                }
                try
                {
                    if (checked(offset + count) > buffer.Length)
                    {
                        throw ExceptionBuilder.InvalidOffsetLength();
                    }
                }
                catch (OverflowException)
                {
                    // If we've overflowed when adding offset and count, then they never would have fit into buffer anyway
                    throw ExceptionBuilder.InvalidOffsetLength();
                }
            }
        }

        private sealed class ConstrainedTextWriter : TextWriter
        {
            private TextWriter _next;
            private int _size;
            private int _written;

            public ConstrainedTextWriter(TextWriter next, int size)
            {
                _next = next;
                _size = size;
                _written = 0;

                if (_size < 1)
                {
                    _size = int.MaxValue;
                }
            }

            public bool IsComplete
            {
                get
                {
                    return _size > 0 && _written >= _size;
                }
            }

            public override Encoding Encoding
            {
                get { return _next.Encoding; }
            }

            public override void Flush()
            {
                _next.Flush();
            }

            public override Task FlushAsync()
            {
                return _next.FlushAsync();
            }

            public override void Write(char value)
            {
                if (_written < _size)
                {
                    _next.Write(value);
                    _written++;
                }
                Debug.Assert(_size < 0 || _written <= _size, $"Length of data written exceeds specified length.  Written: {_written}, specified: {_size}");
            }

            public override void Write(char[] buffer, int index, int count)
            {
                ValidateWriteParameters(buffer, index, count);

                Debug.Assert(_size >= _written);
                count = Math.Min(_size - _written, count);
                if (count > 0)
                {
                    _next.Write(buffer, index, count);
                }
                _written += count;
            }

            public override Task WriteAsync(char value)
            {
                if (_written < _size)
                {
                    _written++;
                    return _next.WriteAsync(value);
                }

                return Task.CompletedTask;
            }

            public override Task WriteAsync(char[] buffer, int index, int count)
            {
                ValidateWriteParameters(buffer, index, count);

                Debug.Assert(_size >= _written);
                count = Math.Min(_size - _written, count);
                if (count > 0)
                {
                    _written += count;
                    return _next.WriteAsync(buffer, index, count);
                }

                return Task.CompletedTask;
            }

            public override Task WriteAsync(string value)
            {
                return WriteAsync(value.ToCharArray());
            }

            internal static void ValidateWriteParameters(char[] buffer, int offset, int count)
            {
                if (buffer == null)
                {
                    throw ADP.ArgumentNull(nameof(buffer));
                }
                if (offset < 0)
                {
                    throw ADP.ArgumentOutOfRange(nameof(offset));
                }
                if (count < 0)
                {
                    throw ADP.ArgumentOutOfRange(nameof(count));
                }
                try
                {
                    if (checked(offset + count) > buffer.Length)
                    {
                        throw ExceptionBuilder.InvalidOffsetLength();
                    }
                }
                catch (OverflowException)
                {
                    // If we've overflowed when adding offset and count, then they never would have fit into buffer anyway
                    throw ExceptionBuilder.InvalidOffsetLength();
                }
            }
        }

        private async Task WriteXmlFeed(XmlDataFeed feed, TdsParserStateObject stateObj, bool needBom, Encoding encoding, int size)
        {
            byte[] preambleToSkip = null;
            if (!needBom)
            {
                preambleToSkip = encoding.GetPreamble();
            }

            XmlWriterSettings writerSettings = _asyncWrite ? AsyncXmlWriterSettings : SyncXmlWriterSettings;

            using ConstrainedTextWriter writer = new ConstrainedTextWriter(new StreamWriter(new TdsOutputStream(this, stateObj, preambleToSkip), encoding), size);
            using XmlWriter ww = XmlWriter.Create(writer, writerSettings);

            if (feed._source.ReadState == ReadState.Initial)
            {
                feed._source.Read();
            }

            while (!feed._source.EOF && !writer.IsComplete)
            {
                // We are copying nodes from a reader to a writer.  This will cause the
                // XmlDeclaration to be emitted despite ConformanceLevel.Fragment above.
                // Therefore, we filter out the XmlDeclaration while copying.
                if (feed._source.NodeType == XmlNodeType.XmlDeclaration)
                {
                    feed._source.Read();
                    continue;
                }

                if (_asyncWrite)
                {
                    await ww.WriteNodeAsync(feed._source, true).ConfigureAwait(false);
                }
                else
                {
                    ww.WriteNode(feed._source, true);
                }
            }

            if (_asyncWrite)
            {
                await ww.FlushAsync().ConfigureAwait(false);
            }
            else
            {
                ww.Flush();
            }
        }

        private async Task WriteTextFeed(TextDataFeed feed, Encoding encoding, bool needBom, TdsParserStateObject stateObj, int size, bool useReadBlock)
        {
            Debug.Assert(encoding == null || !needBom);
            char[] inBuff = ArrayPool<char>.Shared.Rent(constTextBufferSize);

            encoding = encoding ?? TextDataFeed.DefaultEncoding;

            using (ConstrainedTextWriter writer = new ConstrainedTextWriter(new StreamWriter(new TdsOutputStream(this, stateObj, null), encoding), size))
            {
                if (needBom)
                {
                    if (_asyncWrite)
                    {
                        await writer.WriteAsync((char)TdsEnums.XMLUNICODEBOM).ConfigureAwait(false);
                    }
                    else
                    {
                        writer.Write((char)TdsEnums.XMLUNICODEBOM);
                    }
                }

                int nWritten = 0;
                do
                {
                    int nRead = 0;

                    if (_asyncWrite)
                    {
                        if (useReadBlock)
                        {
                            nRead = await feed._source.ReadBlockAsync(inBuff, 0, constTextBufferSize).ConfigureAwait(false);
                        }
                        else
                        {
                            nRead = await feed._source.ReadAsync(inBuff, 0, constTextBufferSize).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        if (useReadBlock)
                        {
                            nRead = feed._source.ReadBlock(inBuff, 0, constTextBufferSize);
                        }
                        else
                        {
                            nRead = feed._source.Read(inBuff, 0, constTextBufferSize);
                        }
                    }

                    if (nRead == 0)
                    {
                        break;
                    }

                    if (_asyncWrite)
                    {
                        await writer.WriteAsync(inBuff, 0, nRead).ConfigureAwait(false);
                    }
                    else
                    {
                        writer.Write(inBuff, 0, nRead);
                    }

                    nWritten += nRead;
                } while (!writer.IsComplete);

                if (_asyncWrite)
                {
                    await writer.FlushAsync().ConfigureAwait(false);
                }
                else
                {
                    writer.Flush();
                }
            }
            ArrayPool<char>.Shared.Return(inBuff, clearArray: true);
        }

        private async Task WriteStreamFeed(StreamDataFeed feed, TdsParserStateObject stateObj, int len)
        {
            byte[] buff = ArrayPool<byte>.Shared.Rent(constBinBufferSize);

            using (TdsOutputStream output = new TdsOutputStream(this, stateObj, null))
            {
                int nWritten = 0;
                do
                {
                    int nRead = 0;
                    int readSize = constBinBufferSize;
                    if (len > 0 && nWritten + readSize > len)
                    {
                        readSize = len - nWritten;
                    }

                    Debug.Assert(readSize >= 0);

                    if (_asyncWrite)
                    {
                        nRead = await feed._source.ReadAsync(buff, 0, readSize).ConfigureAwait(false);
                    }
                    else
                    {
                        nRead = feed._source.Read(buff, 0, readSize);
                    }

                    if (nRead == 0)
                    {
                        return;
                    }

                    if (_asyncWrite)
                    {
                        await output.WriteAsync(buff, 0, nRead).ConfigureAwait(false);
                    }
                    else
                    {
                        output.Write(buff, 0, nRead);
                    }

                    nWritten += nRead;
                } while (len <= 0 || nWritten < len);
            }

            ArrayPool<byte>.Shared.Return(buff, clearArray: true);
        }

        private Task NullIfCompletedWriteTask(Task task)
        {
            if (task == null)
            {
                return null;
            }
            switch (task.Status)
            {
                case TaskStatus.RanToCompletion:
                    return null;
                case TaskStatus.Faulted:
                    throw task.Exception.InnerException;
                case TaskStatus.Canceled:
                    throw SQL.OperationCancelled();
                default:
                    return task;
            }
        }

        /// <summary>
        /// Gets the length of a binary value that is not a SqlType.
        /// </summary>
        /// <param name="value">A byte[] or ReadOnlyMemory&lt;byte&gt;.</param>
        /// <returns>The number of bytes in the value.</returns>
        private static int GetBinaryLength(object value)
        {
            if (value is ReadOnlyMemory<byte> memory)
            {
                return memory.Length;
            }
            return ((byte[])value).Length;
        }

        /// <summary>
        /// Writes a binary value that is not a SqlType.
        /// </summary>
        /// <param name="value">A byte[] or ReadOnlyMemory&lt;byte&gt;.</param>
        /// <param name="length">The number of bytes to write.</param>
        /// <param name="offset">The index in the value of the first byte to write.</param>
        /// <param name="stateObj">The state object to write to.</param>
        /// <param name="canAccumulate">Whether asynchronous packet writes may accumulate.</param>
        /// <returns>A task when the write is pending, or null when it has completed.</returns>
        private static Task WriteBinary(
            object value,
            int length,
            int offset,
            TdsParserStateObject stateObj,
            bool canAccumulate)
        {
            if (value is ReadOnlyMemory<byte> memory)
            {
                // Slice first, so that the range is checked against the memory and not against its
                // backing array. Bytes outside the memory can belong to another user of the array.
                memory = memory.Slice(offset, length);
                if (MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment))
                {
                    return stateObj.WriteByteArray(
                        segment.Array, segment.Count, segment.Offset, canAccumulate);
                }

                // Not backed by an array, for example native memory. A pending write needs an array
                // to continue from.
                return stateObj.WriteByteArray(memory.ToArray(), length, 0, canAccumulate);
            }

            return stateObj.WriteByteArray((byte[])value, length, offset, canAccumulate);
        }

        private Task WriteValue(object value, MetaType type, byte scale, int actualLength, int encodingByteSize, int offset, TdsParserStateObject stateObj, int paramSize, bool isDataFeed)
        {
            return GetTerminationTask(WriteUnterminatedValue(value, type, scale, actualLength, encodingByteSize, offset, stateObj, paramSize, isDataFeed),
                value, type, actualLength, stateObj, isDataFeed);
        }

        // For MAX types, this method can only write everything in one big chunk. If multiple
        // chunk writes needed, please use WritePlpBytes/WritePlpChars
        private Task WriteUnterminatedValue(object value, MetaType type, byte scale, int actualLength, int encodingByteSize, int offset, TdsParserStateObject stateObj, int paramSize, bool isDataFeed)
        {
            Debug.Assert(value != null && (DBNull.Value != value), "unexpected missing or empty object");

            // parameters are always sent over as BIG or N types
            switch (type.NullableType)
            {
                case TdsEnums.SQLFLTN:
                    if (type.FixedLength == 4)
                    {
                        WriteFloat((float)value, stateObj);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "Invalid length for SqlDouble type!");
                        WriteDouble((double)value, stateObj);
                    }

                    break;

                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLIMAGE:
                case TdsEnums.SQLUDT:
                case TdsEnums.SQLVECTOR:
                    {
                        // An array or memory should be in the object
                        Debug.Assert(isDataFeed || value is byte[] || value is ReadOnlyMemory<byte>,
                            "Value should be an array or memory of bytes");
                        Debug.Assert(!isDataFeed || value is StreamDataFeed, "Value should be a stream");

                        if (isDataFeed)
                        {
                            Debug.Assert(type.IsPlp, "Stream assigned to non-PLP was not converted!");
                            return NullIfCompletedWriteTask(WriteStreamFeed((StreamDataFeed)value, stateObj, paramSize));
                        }
                        else
                        {
                            if (type.IsPlp)
                            {
                                WriteInt(actualLength, stateObj);               // chunk length
                            }
                            return WriteBinary(value, actualLength, offset, stateObj, canAccumulate: false);
                        }
                    }

                case TdsEnums.SQLUNIQUEID:
                    {
                        Debug.Assert(actualLength == 16, "Invalid length for guid type in com+ object");
                        WriteGuid((Guid)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLBITN:
                    {
                        Debug.Assert(type.FixedLength == 1, "Invalid length for SqlBoolean type");
                        if ((bool)value == true)
                        {
                            stateObj.WriteByte(1);
                        }
                        else
                        {
                            stateObj.WriteByte(0);
                        }

                        break;
                    }

                case TdsEnums.SQLINTN:
                    if (type.FixedLength == 1)
                    {
                        stateObj.WriteByte((byte)value);
                    }
                    else if (type.FixedLength == 2)
                    {
                        WriteShort((short)value, stateObj);
                    }
                    else if (type.FixedLength == 4)
                    {
                        WriteInt((int)value, stateObj);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "invalid length for SqlIntN type:  " + type.FixedLength.ToString(CultureInfo.InvariantCulture));
                        WriteLong((long)value, stateObj);
                    }

                    break;

                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    {
                        Debug.Assert(!isDataFeed || (value is TextDataFeed || value is XmlDataFeed), "Value must be a TextReader or XmlReader");
                        Debug.Assert(isDataFeed || (value is string || value is byte[]), "Value is a byte array or string");

                        if (isDataFeed)
                        {
                            Debug.Assert(type.IsPlp, "Stream assigned to non-PLP was not converted!");
                            TextDataFeed tdf = value as TextDataFeed;
                            if (tdf == null)
                            {
                                return NullIfCompletedWriteTask(WriteXmlFeed((XmlDataFeed)value, stateObj, needBom: true, encoding: _defaultEncoding, size: paramSize));
                            }
                            else
                            {
                                return NullIfCompletedWriteTask(WriteTextFeed(tdf, _defaultEncoding, false, stateObj, paramSize, true));
                            }
                        }
                        else
                        {
                            if (type.IsPlp)
                            {
                                WriteInt(encodingByteSize, stateObj);               // chunk length
                            }
                            if (value is byte[])
                            { // If LazyMat non-filled blob, send cookie rather than value
                                return stateObj.WriteByteArray((byte[])value, actualLength, 0, canAccumulate: false);
                            }
                            else
                            {
                                return WriteEncodingChar((string)value, actualLength, offset, _defaultEncoding, stateObj, canAccumulate: false);
                            }
                        }
                    }
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                case TdsEnums.SQLXMLTYPE:
                case TdsEnums.SQLJSON:
                    {
                        Debug.Assert(!isDataFeed || (value is TextDataFeed || value is XmlDataFeed), "Value must be a TextReader or XmlReader");
                        Debug.Assert(isDataFeed || (value is string || value is byte[]), "Value is a byte array or string");

                        if (isDataFeed)
                        {
                            Debug.Assert(type.IsPlp, "Stream assigned to non-PLP was not converted!");
                            TextDataFeed tdf = value as TextDataFeed;
                            if (tdf == null)
                            {
                                return NullIfCompletedWriteTask(WriteXmlFeed((XmlDataFeed)value, stateObj, IsBOMNeeded(type, value), Encoding.Unicode, paramSize));
                            }
                            else
                            {
                                Encoding encoding = type.NullableType == TdsEnums.SQLJSON ? new UTF8Encoding() : null;
                                bool useReadBlock = type.NullableType == TdsEnums.SQLJSON ? false : true;
                                return NullIfCompletedWriteTask(WriteTextFeed(tdf, encoding, IsBOMNeeded(type, value), stateObj, paramSize, useReadBlock));
                            }
                        }
                        else
                        {
                            if (type.IsPlp)
                            {
                                if (type.NullableType == TdsEnums.SQLJSON)
                                {
                                    // TODO : Performance and BOM check. Saurabh
                                    byte[] jsonAsBytes = Encoding.UTF8.GetBytes((string)value);
                                    WriteInt(jsonAsBytes.Length, stateObj);
                                    return stateObj.WriteByteArray(jsonAsBytes, jsonAsBytes.Length, 0, canAccumulate: false);
                                }
                                else if (IsBOMNeeded(type, value))
                                {
                                    WriteInt(actualLength + 2, stateObj);               // chunk length
                                    WriteShort(TdsEnums.XMLUNICODEBOM, stateObj);
                                }
                                else
                                {
                                    WriteInt(actualLength, stateObj);               // chunk length
                                }
                            }
                            if (value is byte[])
                            { // If LazyMat non-filled blob, send cookie rather than value
                                return stateObj.WriteByteArray((byte[])value, actualLength, 0, canAccumulate: false);
                            }
                            else
                            {
                                // convert to cchars instead of cbytes
                                actualLength >>= 1;
                                return WriteString((string)value, actualLength, offset, stateObj, canAccumulate: false);
                            }
                        }
                    }
                case TdsEnums.SQLNUMERICN:
                    Debug.Assert(type.FixedLength <= 17, "Decimal length cannot be greater than 17 bytes");
                    WriteDecimal((decimal)value, stateObj);
                    break;

                case TdsEnums.SQLDATETIMN:
                    Debug.Assert(type.FixedLength <= 0xff, "Invalid Fixed Length");

                    TdsDateTime dt = MetaType.FromDateTime((DateTime)value, (byte)type.FixedLength);

                    if (type.FixedLength == 4)
                    {
                        if (0 > dt.days || dt.days > ushort.MaxValue)
                        {
                            throw SQL.SmallDateTimeOverflow(MetaType.ToDateTime(dt.days, dt.time, 4).ToString(CultureInfo.InvariantCulture));
                        }

                        WriteShort(dt.days, stateObj);
                        WriteShort(dt.time, stateObj);
                    }
                    else
                    {
                        WriteInt(dt.days, stateObj);
                        WriteInt(dt.time, stateObj);
                    }

                    break;

                case TdsEnums.SQLMONEYN:
                    {
                        WriteCurrency((decimal)value, type.FixedLength, stateObj);
                        break;
                    }

                case TdsEnums.SQLDATE:
                    {
                        WriteDate((DateTime)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLTIME:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    WriteTime((TimeSpan)value, scale, actualLength, stateObj);
                    break;

                case TdsEnums.SQLDATETIME2:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    WriteDateTime2((DateTime)value, scale, actualLength, stateObj);
                    break;

                case TdsEnums.SQLDATETIMEOFFSET:
                    WriteDateTimeOffset((DateTimeOffset)value, scale, actualLength, stateObj);
                    break;

                default:
                    Debug.Fail("Unknown TdsType!" + type.NullableType.ToString("x2", (IFormatProvider)null));
                    break;
            } // switch
            // return point for accumulated writes, note: non-accumulated writes returned from their case statements
            return null;
            // Debug.WriteLine("value:  " + value.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Write parameter encryption metadata and returns a task if necessary.
        /// </summary>
        private Task WriteEncryptionMetadata(Task terminatedWriteTask, SqlColumnEncryptionInputParameterInfo columnEncryptionParameterInfo, TdsParserStateObject stateObj)
        {
            Debug.Assert(columnEncryptionParameterInfo != null, @"columnEncryptionParameterInfo cannot be null");
            Debug.Assert(stateObj != null, @"stateObj cannot be null");

            // If there is not task already, simply write the encryption metadata synchronously.
            if (terminatedWriteTask == null)
            {
                WriteEncryptionMetadata(columnEncryptionParameterInfo, stateObj);
                return null;
            }
            else
            {
                // Otherwise, create a continuation task to write the encryption metadata after the previous write completes.
                return AsyncHelper.CreateContinuationTaskWithState(
                    terminatedWriteTask,
                    state1: columnEncryptionParameterInfo,
                    state2: stateObj,
                    onSuccess: WriteEncryptionMetadata);
            }
        }

        /// <summary>
        /// Write parameter encryption metadata.
        /// </summary>
        private void WriteEncryptionMetadata(SqlColumnEncryptionInputParameterInfo columnEncryptionParameterInfo, TdsParserStateObject stateObj)
        {
            Debug.Assert(columnEncryptionParameterInfo != null, @"columnEncryptionParameterInfo cannot be null");
            Debug.Assert(stateObj != null, @"stateObj cannot be null");

            // Write the TypeInfo.
            WriteSmiTypeInfo(columnEncryptionParameterInfo.ParameterMetadata, stateObj);

            // Write the serialized array in columnEncryptionParameterInfo.
            stateObj.WriteByteArray(columnEncryptionParameterInfo.SerializedWireFormat,
                                    columnEncryptionParameterInfo.SerializedWireFormat.Length,
                                    offsetBuffer: 0);
        }

        // For MAX types, this method can only write everything in one big chunk. If multiple
        // chunk writes needed, please use WritePlpBytes/WritePlpChars
        private byte[] SerializeUnencryptedValue(object value, MetaType type, byte scale, int actualLength, int offset, bool isDataFeed, byte normalizationVersion, TdsParserStateObject stateObj)
        {
            Debug.Assert(value != null && (DBNull.Value != value), "unexpected missing or empty object");

            if (normalizationVersion != 0x01)
            {
                throw SQL.UnsupportedNormalizationVersion(normalizationVersion);
            }

            // parameters are always sent over as BIG or N types
            switch (type.NullableType)
            {
                case TdsEnums.SQLFLTN:
                    if (type.FixedLength == 4)
                    {
                        return SerializeFloat((Single)value);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "Invalid length for SqlDouble type!");
                        return SerializeDouble((Double)value);
                    }

                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLIMAGE:
                case TdsEnums.SQLUDT:
                    {
                        Debug.Assert(!isDataFeed, "We cannot serialize streams");
                        Debug.Assert(value is byte[] || value is ReadOnlyMemory<byte>,
                            "Value should be an array or memory of bytes");

                        if (value is ReadOnlyMemory<byte> memory)
                        {
                            return memory.Slice(offset, actualLength).ToArray();
                        }

                        byte[] b = new byte[actualLength];
                        Buffer.BlockCopy((byte[])value, offset, b, 0, actualLength);
                        return b;
                    }

                case TdsEnums.SQLUNIQUEID:
                    {
                        System.Guid guid = (System.Guid)value;
                        byte[] b = guid.ToByteArray();

                        Debug.Assert((actualLength == b.Length) && (actualLength == 16), "Invalid length for guid type in com+ object");
                        return b;
                    }

                case TdsEnums.SQLBITN:
                    {
                        Debug.Assert(type.FixedLength == 1, "Invalid length for SqlBoolean type");

                        // We normalize to allow conversion across data types. BIT is serialized into a BIGINT.
                        return SerializeLong((bool)value == true ? 1 : 0, stateObj);
                    }

                case TdsEnums.SQLINTN:
                    if (type.FixedLength == 1)
                    {
                        return SerializeLong((byte)value, stateObj);
                    }

                    if (type.FixedLength == 2)
                    {
                        return SerializeLong((Int16)value, stateObj);
                    }

                    if (type.FixedLength == 4)
                    {
                        return SerializeLong((Int32)value, stateObj);
                    }

                    Debug.Assert(type.FixedLength == 8, "invalid length for SqlIntN type:  " + type.FixedLength.ToString(CultureInfo.InvariantCulture));
                    return SerializeLong((Int64)value, stateObj);

                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    {
                        Debug.Assert(!isDataFeed, "We cannot serialize streams");
                        Debug.Assert((value is string || value is byte[]), "Value is a byte array or string");

                        if (value is byte[])
                        { // If LazyMat non-filled blob, send cookie rather than value
                            byte[] b = new byte[actualLength];
                            Buffer.BlockCopy((byte[])value, 0, b, 0, actualLength);
                            return b;
                        }
                        else
                        {
                            return SerializeEncodingChar((string)value, actualLength, offset, _defaultEncoding);
                        }
                    }
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                case TdsEnums.SQLXMLTYPE:
                    {
                        Debug.Assert(!isDataFeed, "We cannot serialize streams");
                        Debug.Assert((value is string || value is byte[]), "Value is a byte array or string");

                        if (value is byte[])
                        { // If LazyMat non-filled blob, send cookie rather than value
                            byte[] b = new byte[actualLength];
                            Buffer.BlockCopy((byte[])value, 0, b, 0, actualLength);
                            return b;
                        }
                        else
                        { // convert to cchars instead of cbytes
                            actualLength >>= 1;
                            return SerializeString((string)value, actualLength, offset);
                        }
                    }
                case TdsEnums.SQLNUMERICN:
                    Debug.Assert(type.FixedLength <= 17, "Decimal length cannot be greater than 17 bytes");
                    return SerializeDecimal((Decimal)value, stateObj);

                case TdsEnums.SQLDATETIMN:
                    Debug.Assert(type.FixedLength <= 0xff, "Invalid Fixed Length");

                    TdsDateTime dt = MetaType.FromDateTime((DateTime)value, (byte)type.FixedLength);

                    if (type.FixedLength == 4)
                    {
                        if (0 > dt.days || dt.days > UInt16.MaxValue)
                        {
                            throw SQL.SmallDateTimeOverflow(MetaType.ToDateTime(dt.days, dt.time, 4).ToString(CultureInfo.InvariantCulture));
                        }

                        if (stateObj._bIntBytes == null)
                        {
                            stateObj._bIntBytes = new byte[4];
                        }

                        byte[] b = stateObj._bIntBytes;
                        int current = 0;

                        byte[] bPart = SerializeShort(dt.days, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 2);
                        current += 2;

                        bPart = SerializeShort(dt.time, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 2);

                        return b;
                    }
                    else
                    {
                        if (stateObj._bLongBytes == null)
                        {
                            stateObj._bLongBytes = new byte[8];
                        }
                        byte[] b = stateObj._bLongBytes;
                        int current = 0;

                        byte[] bPart = SerializeInt(dt.days, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 4);
                        current += 4;

                        bPart = SerializeInt(dt.time, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 4);

                        return b;
                    }

                case TdsEnums.SQLMONEYN:
                    {
                        return SerializeCurrency((Decimal)value, type.FixedLength, stateObj);
                    }

                case TdsEnums.SQLDATE:
                    {
                        return SerializeDate((DateTime)value);
                    }

                case TdsEnums.SQLTIME:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    return SerializeTime((TimeSpan)value, scale, actualLength);

                case TdsEnums.SQLDATETIME2:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    return SerializeDateTime2((DateTime)value, scale, actualLength);

                case TdsEnums.SQLDATETIMEOFFSET:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    return SerializeDateTimeOffset((DateTimeOffset)value, scale, actualLength);

                default:
                    throw SQL.UnsupportedDatatypeEncryption(type.TypeName);
            } // switch
        }

        // For MAX types, this method can only write everything in one big chunk. If multiple
        // chunk writes needed, please use WritePlpBytes/WritePlpChars
        private byte[] SerializeUnencryptedSqlValue(object value, MetaType type, int actualLength, int offset, byte normalizationVersion, TdsParserStateObject stateObj)
        {
            Debug.Assert(((type.NullableType == TdsEnums.SQLXMLTYPE) ||
                   (value is INullable && !((INullable)value).IsNull)),
                   "unexpected null SqlType!");

            if (normalizationVersion != 0x01)
            {
                throw SQL.UnsupportedNormalizationVersion(normalizationVersion);
            }

            // parameters are always sent over as BIG or N types
            switch (type.NullableType)
            {
                case TdsEnums.SQLFLTN:
                    if (type.FixedLength == 4)
                    {
                        return SerializeFloat(((SqlSingle)value).Value);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "Invalid length for SqlDouble type!");
                        return SerializeDouble(((SqlDouble)value).Value);
                    }

                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLIMAGE:
                    {
                        byte[] b = new byte[actualLength];

                        if (value is SqlBinary sqlBin)
                        {
                            Buffer.BlockCopy(sqlBin.Value, offset, b, 0, actualLength);
                        }
                        else
                        {
                            Debug.Assert(value is SqlBytes);
                            Buffer.BlockCopy(((SqlBytes)value).Value, offset, b, 0, actualLength);
                        }
                        return b;
                    }

                case TdsEnums.SQLUNIQUEID:
                    {
                        byte[] b = ((SqlGuid)value).ToByteArray();

                        Debug.Assert((actualLength == b.Length) && (actualLength == 16), "Invalid length for guid type in com+ object");
                        return b;
                    }

                case TdsEnums.SQLBITN:
                    {
                        Debug.Assert(type.FixedLength == 1, "Invalid length for SqlBoolean type");

                        // We normalize to allow conversion across data types. BIT is serialized into a BIGINT.
                        return SerializeLong(((SqlBoolean)value).Value == true ? 1 : 0, stateObj);
                    }

                case TdsEnums.SQLINTN:
                    // We normalize to allow conversion across data types. All data types below are serialized into a BIGINT.
                    if (type.FixedLength == 1)
                    {
                        return SerializeLong(((SqlByte)value).Value, stateObj);
                    }

                    if (type.FixedLength == 2)
                    {
                        return SerializeLong(((SqlInt16)value).Value, stateObj);
                    }

                    if (type.FixedLength == 4)
                    {
                        return SerializeLong(((SqlInt32)value).Value, stateObj);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "invalid length for SqlIntN type:  " + type.FixedLength.ToString(CultureInfo.InvariantCulture));
                        return SerializeLong(((SqlInt64)value).Value, stateObj);
                    }

                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    if (value is SqlChars sqlChSer)
                    {
                        String sch = new String(sqlChSer.Value);
                        return SerializeEncodingChar(sch, actualLength, offset, _defaultEncoding);
                    }
                    else
                    {
                        Debug.Assert(value is SqlString);
                        return SerializeEncodingChar(((SqlString)value).Value, actualLength, offset, _defaultEncoding);
                    }


                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                case TdsEnums.SQLXMLTYPE:
                    // convert to cchars instead of cbytes
                    // Xml type is already converted to string through GetCoercedValue
                    if (actualLength != 0)
                    {
                        actualLength >>= 1;
                    }

                    if (value is SqlChars sqlChArr)
                    {
                        return SerializeCharArray(sqlChArr.Value, actualLength, offset);
                    }
                    else
                    {
                        Debug.Assert(value is SqlString);
                        return SerializeString(((SqlString)value).Value, actualLength, offset);
                    }

                case TdsEnums.SQLNUMERICN:
                    Debug.Assert(type.FixedLength <= 17, "Decimal length cannot be greater than 17 bytes");
                    return SerializeSqlDecimal((SqlDecimal)value, stateObj);

                case TdsEnums.SQLDATETIMN:
                    SqlDateTime dt = (SqlDateTime)value;

                    if (type.FixedLength == 4)
                    {
                        if (0 > dt.DayTicks || dt.DayTicks > UInt16.MaxValue)
                        {
                            throw SQL.SmallDateTimeOverflow(dt.ToString());
                        }

                        if (stateObj._bIntBytes == null)
                        {
                            stateObj._bIntBytes = new byte[4];
                        }

                        byte[] b = stateObj._bIntBytes;
                        int current = 0;

                        byte[] bPart = SerializeShort(dt.DayTicks, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 2);
                        current += 2;

                        bPart = SerializeShort(dt.TimeTicks / SqlDateTime.SQLTicksPerMinute, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 2);

                        return b;
                    }
                    else
                    {
                        if (stateObj._bLongBytes == null)
                        {
                            stateObj._bLongBytes = new byte[8];
                        }

                        byte[] b = stateObj._bLongBytes;
                        int current = 0;

                        byte[] bPart = SerializeInt(dt.DayTicks, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 4);
                        current += 4;

                        bPart = SerializeInt(dt.TimeTicks, stateObj);
                        Buffer.BlockCopy(bPart, 0, b, current, 4);

                        return b;
                    }

                case TdsEnums.SQLMONEYN:
                    {
                        return SerializeSqlMoney((SqlMoney)value, type.FixedLength, stateObj);
                    }

                default:
                    throw SQL.UnsupportedDatatypeEncryption(type.TypeName);
            } // switch
        }

        //
        // we always send over nullable types for parameters so we always write the varlen fields
        //

        internal void WriteParameterVarLen(MetaType type, int size, bool isNull, TdsParserStateObject stateObj, bool unknownLength = false)
        {
            if (type.IsLong)
            { // text/image/SQLVariant have a 4 byte length, plp datatypes have 8 byte lengths
                if (isNull)
                {
                    if (type.IsPlp)
                    {
                        WriteLong(unchecked((long)TdsEnums.SQL_PLP_NULL), stateObj);
                    }
                    else
                    {
                        WriteInt(unchecked((int)TdsEnums.VARLONGNULL), stateObj);
                    }
                }
                else if (type.NullableType is TdsEnums.SQLXMLTYPE or TdsEnums.SQLJSON || unknownLength)
                {
                    WriteUnsignedLong(TdsEnums.SQL_PLP_UNKNOWNLEN, stateObj);
                }
                else if (type.IsPlp)
                {
                    // Non-xml plp types
                    WriteLong((long)size, stateObj);
                }
                else
                {
                    WriteInt(size, stateObj);
                }
            }
            else if (type.IsVarTime)
            {
                if (isNull)
                {
                    stateObj.WriteByte(TdsEnums.FIXEDNULL);
                }
                else
                {
                    stateObj.WriteByte((byte)size);
                }
            }
            else if (false == type.IsFixed)
            { // non-long but variable length column, must be a BIG* type: 2 byte length
                if (isNull)
                {
                    WriteShort(TdsEnums.VARNULL, stateObj);
                }
                else
                {
                    WriteShort(size, stateObj);
                }
            }
            else
            {
                if (isNull)
                {
                    stateObj.WriteByte(TdsEnums.FIXEDNULL);
                }
                else
                {
                    Debug.Assert(type.FixedLength <= 0xff, "WriteParameterVarLen: invalid one byte length!");
                    stateObj.WriteByte((byte)(type.FixedLength & 0xff)); // 1 byte for everything else
                }
            }
        }

        // Reads the next chunk in a nvarchar(max) data stream.
        // This call must be preceeded by a call to ReadPlpLength or ReadDataLength.
        // Will not start reading into the next chunk if bytes requested is larger than
        // the current chunk length. Do another ReadPlpLength, ReadPlpUnicodeChars in that case.
        // Returns the actual chars read
        private TdsOperationStatus TryReadPlpUnicodeCharsChunk(char[] buff, int offst, int len, TdsParserStateObject stateObj, out int charsRead)
        {
            Debug.Assert((buff == null && len == 0) || (buff.Length >= offst + len), "Invalid length sent to ReadPlpUnicodeChars()!");
            Debug.Assert((stateObj._longlen != 0) && (stateObj._longlen != TdsEnums.SQL_PLP_NULL),
                        "Out of sync plp read request");
            if (stateObj._longlenleft == 0)
            {
                Debug.Fail("Out of sync read request");
                charsRead = 0;
                return TdsOperationStatus.Done;
            }

            int charsToRead = len;

            // stateObj._longlenleft is in bytes
            if ((stateObj._longlenleft / 2) < (ulong)len)
            {
                charsToRead = (int)(stateObj._longlenleft >> 1);
            }

            TdsOperationStatus result = stateObj.TryReadChars(buff, offst, charsToRead, out charsRead);
            if (result != TdsOperationStatus.Done)
            {
                charsRead = 0;
                return result;
            }
            stateObj._longlenleft -= ((ulong)charsRead << 1);
            return TdsOperationStatus.Done;
        }

        internal int ReadPlpUnicodeChars(ref char[] buff, int offst, int len, TdsParserStateObject stateObj)
        {
            int charsRead;
            bool rentedBuff = false;
            Debug.Assert(stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadPlpUnicodeChars(ref buff, offst, len, stateObj, out charsRead, supportRentedBuff: false, ref rentedBuff);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return charsRead;
        }

        internal TdsOperationStatus TryReadPlpUnicodeCharsWithContinue(TdsParserStateObject stateObj, int length, out string resultString)
        {
            resultString = null;
            char[] temp = null;
            bool buffIsRented = false;
            int startOffset = 0;

            stateObj.RequestContinue(true);
            (bool canContinue, bool isStarting, bool isContinuing) = stateObj.GetSnapshotStatuses();

            if (canContinue)
            {
                temp = stateObj.TryTakeSnapshotStorage() as char[];
                Debug.Assert(temp != null || !isContinuing, "if continuing stored buffer must be present to contain previous data to continue from");
                Debug.Assert(temp == null || length == int.MaxValue || temp.Length == length, "stored buffer length must be null or must have been created with the correct length");

                if (temp != null)
                {
                    startOffset = stateObj.GetSnapshotTotalSize();
                }
            }

            TdsOperationStatus result = TryReadPlpUnicodeChars(
                ref temp,
                0,
                length >> 1,
                stateObj,
                out length,
                supportRentedBuff: !canContinue, // do not use the arraypool if we are going to keep the buffer in the snapshot
                rentedBuff: ref buffIsRented,
                startOffset,
                canContinue
            );

            if (result == TdsOperationStatus.Done)
            {
                if (length > 0)
                {
                    resultString = new string(temp, 0, length);
                }
                else
                {
                    resultString = string.Empty;
                }

                if (buffIsRented)
                {
                    // do not use clearArray:true on the rented array because it can be massively larger
                    // than the space we've used and we would incur performance clearing memory that
                    // we haven't used and can't leak out information.
                    // clear only the length that we know we have used.
                    temp.AsSpan(0, length).Clear();
                    ArrayPool<char>.Shared.Return(temp, clearArray: false);
                    temp = null;
                }
            }
            else if (result == TdsOperationStatus.NeedMoreData)
            {
                if (canContinue)
                {
                    stateObj.SetSnapshotStorage(temp);
                }
            }

            return result;
        }

        internal TdsOperationStatus TryReadPlpUnicodeChars(
            ref char[] buff,
            int offst,
            int len,
            TdsParserStateObject stateObj,
            out int totalCharsRead,
            bool supportRentedBuff,
            ref bool rentedBuff
        )
        {
            return TryReadPlpUnicodeChars(ref buff, offst, len, stateObj, out totalCharsRead, supportRentedBuff, ref rentedBuff, 0, false);
        }

        // Reads the requested number of chars from a plp data stream, or the entire data if
        // requested length is -1 or larger than the actual length of data. First call to this method
        //  should be preceeded by a call to ReadPlpLength or ReadDataLength.
        // Returns the actual chars read.
        internal TdsOperationStatus TryReadPlpUnicodeChars(
            ref char[] buff,
            int offst,
            int len,
            TdsParserStateObject stateObj,
            out int totalCharsRead,
            bool supportRentedBuff,
            ref bool rentedBuff,
            int startOffsetByteCount,
            bool writeDataSizeToSnapshot
        )
        {
            int charsRead = 0;
            int charsLeft = 0;

            if (stateObj._longlen == 0)
            {
                Debug.Assert(stateObj._longlenleft == 0);
                totalCharsRead = startOffsetByteCount / 2;
                return TdsOperationStatus.Done;       // No data
            }

            Debug.Assert((ulong)stateObj._longlen != TdsEnums.SQL_PLP_NULL, "Out of sync plp read request");
            Debug.Assert(
                (buff == null && offst == 0)
                ||
                (buff.Length >= offst + len)
                ||
                (buff.Length >= (startOffsetByteCount >> 1) + 1),
                "Invalid length sent to ReadPlpUnicodeChars()!"
            );
            charsLeft = len;

            // If total data length is known up front from the plp header by being not SQL_PLP_UNKNOWNLEN
            //  and the number of chars required is less than int.max/2 allocate the entire buffer now to avoid
            //  later needing to repeatedly allocate new target buffers and copy data as we discover new data
            if (buff == null && stateObj._longlen != TdsEnums.SQL_PLP_UNKNOWNLEN && stateObj._longlen < (int.MaxValue >> 1))
            {
                int stateLen = (int)stateObj._longlen >> 1;
                if (supportRentedBuff && stateLen < 1073741824) // 1 Gib
                {
                    buff = ArrayPool<char>.Shared.Rent(Math.Min(stateLen, len));
                    rentedBuff = true;
                }
                else
                {
                    buff = new char[Math.Min(stateLen, len)];
                    rentedBuff = false;
                }
            }

            TdsOperationStatus result;

            bool partialReadInProgress = (startOffsetByteCount & 0x1) == 1;
            bool restartingDataSizeCount = startOffsetByteCount == 0;
            // -1 is never a packet ID, so the first packet the value is read from always counts as new.
            int currentPacketId = -1;

            if (stateObj._longlenleft == 0)
            {
                result = stateObj.TryReadPlpLength(false, out _);
                if (result != TdsOperationStatus.Done)
                {
                    totalCharsRead = 0;
                    return result;
                }
                if (stateObj._longlenleft == 0)
                { // Data read complete
                    totalCharsRead = 0;
                    return TdsOperationStatus.Done;
                }
            }

            totalCharsRead = (startOffsetByteCount >> 1);
            charsLeft -= totalCharsRead;
            offst += totalCharsRead;

            while (charsLeft > 0)
            {
                if (!partialReadInProgress)
                {
                    charsRead = (int)Math.Min((stateObj._longlenleft + 1) >> 1, (ulong)charsLeft);
                    if ((buff == null) || (buff.Length < (offst + charsRead)))
                    {
                        char[] newbuf;
                        bool returnRentedBufferAfterCopy = rentedBuff;
                        if (supportRentedBuff && (offst + charsRead) < 1073741824) // 1 Gib
                        {
                            newbuf = ArrayPool<char>.Shared.Rent(offst + charsRead);
                            rentedBuff = true;
                        }
                        else
                        {
                            // grow by an arbitrary number of packets to avoid needing to reallocate
                            //  the newbuf on each loop iteration of long packet sequences which causes
                            //  a performance problem as we spend large amounts of time copying and in gc
                            newbuf = new char[offst + charsRead + (stateObj.GetPacketSize() * 8)];
                            rentedBuff = false;
                        }

                        if (buff != null)
                        {
                            Buffer.BlockCopy(buff, 0, newbuf, 0, offst * 2);
                            if (returnRentedBufferAfterCopy)
                            {
                                buff.AsSpan(0, offst).Clear();
                                ArrayPool<char>.Shared.Return(buff, clearArray: false);
                            }
                        }
                        buff = newbuf;
                        newbuf = null;
                    }
                    if (charsRead > 0)
                    {
                        result = TryReadPlpUnicodeCharsChunk(buff, offst, charsRead, stateObj, out charsRead);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        charsLeft -= charsRead;
                        offst += charsRead;
                        totalCharsRead += charsRead;

                        if (writeDataSizeToSnapshot)
                        {
                            currentPacketId = IncrementSnapshotDataSize(stateObj, restartingDataSizeCount, currentPacketId, charsRead * 2);
                        }
                    }
                }

                // Special case single byte
                if (
                    (stateObj._longlenleft == 1 || partialReadInProgress)
                    && (charsLeft > 0)
                )
                {
                    byte b1 = 0;
                    byte b2 = 0;
                    if (partialReadInProgress)
                    {
                        partialReadInProgress = false;
                        // we're resuming with a partial char in the buffer so we need to load the byte
                        // from the char buffer and put it into b1 so we can combine it with the second
                        // half later
                        b1 = (byte)(buff[offst] & 0x00ff);
                    }
                    else
                    {
                        result = stateObj.TryReadByte(out b1);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        stateObj._longlenleft--;
                        if (writeDataSizeToSnapshot)
                        {
                            // we need to write the single b1 byte to the array because we may run out of data
                            // and need to wait for another packet
                            buff[offst] = (char)((b1 & 0xff));
                            currentPacketId = IncrementSnapshotDataSize(stateObj, restartingDataSizeCount, currentPacketId, 1);
                        }

                        result = stateObj.TryReadPlpLength(false, out _);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        Debug.Assert((stateObj._longlenleft != 0), "ReadPlpUnicodeChars: Odd byte left at the end!");
                    }

                    result = stateObj.TryReadByte(out b2);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    stateObj._longlenleft--;
                    // Put it at the end of the array. At this point we know we have an extra byte.
                    buff[offst] = (char)(((b2 & 0xff) << 8) + (b1 & 0xff));
                    offst = checked((int)offst + 1);
                    charsRead++;
                    charsLeft--;
                    totalCharsRead++;

                    if (writeDataSizeToSnapshot)
                    {
                        currentPacketId = IncrementSnapshotDataSize(stateObj, restartingDataSizeCount, currentPacketId, 1);
                    }
                }
                if (stateObj._longlenleft == 0)
                {
                    // Read the next chunk or cleanup state if hit the end
                    result = stateObj.TryReadPlpLength(false, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                if (stateObj._longlenleft == 0)   // Data read complete
                {
                    break;
                }
            }

            if (writeDataSizeToSnapshot)
            {
                stateObj.SetSnapshotStorage(null);
                stateObj.ClearSnapshotDataSize();
            }

            return TdsOperationStatus.Done;

            static int IncrementSnapshotDataSize(TdsParserStateObject stateObj, bool resetting, int previousPacketId, int value)
            {
                int current = 0;
                if (resetting)
                {
                    int currentPacketId = stateObj.GetSnapshotPacketID();
                    if (previousPacketId == currentPacketId)
                    {
                        // we have already reset it the first time we saw it so just add normally
                        current = stateObj.GetSnapshotDataSize();
                    }
                    else
                    {
                        // a packet we haven't seen before, reset the size
                        current = 0;
                    }

                    stateObj.AddSnapshotDataSize(current + value);

                    // return new packetid so next time we see this packet we know it isn't new
                    return currentPacketId;
                }
                else
                {
                    current = stateObj.GetSnapshotDataSize();
                    stateObj.AddSnapshotDataSize(current + value);
                    return previousPacketId;
                }
            }
        }

        internal int ReadPlpAnsiChars(ref char[] buff, int offst, int len, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            int charsRead = 0;
            int charsLeft = 0;
            int bytesRead = 0;
            int totalcharsRead = 0;

            if (stateObj._longlen == 0)
            {
                Debug.Assert(stateObj._longlenleft == 0);
                return 0;       // No data
            }

            Debug.Assert(((ulong)stateObj._longlen != TdsEnums.SQL_PLP_NULL),
                    "Out of sync plp read request");

            Debug.Assert((buff == null && offst == 0) || (buff.Length >= offst + len), "Invalid length sent to ReadPlpAnsiChars()!");
            charsLeft = len;

            if (stateObj._longlenleft == 0)
            {
                stateObj.ReadPlpLength(false);
                if (stateObj._longlenleft == 0)
                {// Data read complete
                    stateObj._plpdecoder = null;
                    return 0;
                }
            }

            if (stateObj._plpdecoder == null)
            {
                Encoding enc = metadata.Encoding;

                if (enc == null)
                {
                    if (_defaultEncoding == null)
                    {
                        ThrowUnsupportedCollationEncountered(stateObj);
                    }

                    enc = _defaultEncoding;
                }
                stateObj._plpdecoder = enc.GetDecoder();
            }

            while (charsLeft > 0)
            {
                bytesRead = (int)Math.Min(stateObj._longlenleft, (ulong)charsLeft);
                if ((stateObj._bTmp == null) || (stateObj._bTmp.Length < bytesRead))
                {
                    // Grow the array
                    stateObj._bTmp = new byte[bytesRead];
                }

                bytesRead = stateObj.ReadPlpBytesChunk(stateObj._bTmp, 0, bytesRead);

                charsRead = stateObj._plpdecoder.GetChars(stateObj._bTmp, 0, bytesRead, buff, offst);
                charsLeft -= charsRead;
                offst += charsRead;
                totalcharsRead += charsRead;
                if (stateObj._longlenleft == 0)  // Read the next chunk or cleanup state if hit the end
                {
                    stateObj.ReadPlpLength(false);
                }

                if (stateObj._longlenleft == 0)
                { // Data read complete
                    stateObj._plpdecoder = null;
                    break;
                }
            }
            return (totalcharsRead);
        }

        // ensure value is not null and does not have an NBC bit set for it before using this method
        internal ulong SkipPlpValue(ulong cb, TdsParserStateObject stateObj)
        {
            ulong skipped;
            Debug.Assert(stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TrySkipPlpValue(cb, stateObj, out skipped);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return skipped;
        }

        internal TdsOperationStatus TrySkipPlpValue(ulong cb, TdsParserStateObject stateObj, out ulong totalBytesSkipped)
        {
            // Read and skip cb bytes or until  ReadPlpLength returns 0.
            int bytesSkipped;
            TdsOperationStatus result;
            totalBytesSkipped = 0;

            if (stateObj._longlenleft == 0)
            {
                result = stateObj.TryReadPlpLength(false, out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            while ((totalBytesSkipped < cb) &&
                    (stateObj._longlenleft > 0))
            {
                if (stateObj._longlenleft > int.MaxValue)
                {
                    bytesSkipped = int.MaxValue;
                }
                else
                {
                    bytesSkipped = (int)stateObj._longlenleft;
                }

                bytesSkipped = ((cb - totalBytesSkipped) < (ulong)bytesSkipped) ? (int)(cb - totalBytesSkipped) : bytesSkipped;

                result = stateObj.TrySkipBytes(bytesSkipped);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                stateObj._longlenleft -= (ulong)bytesSkipped;
                totalBytesSkipped += (ulong)bytesSkipped;

                if (stateObj._longlenleft == 0)
                {
                    result = stateObj.TryReadPlpLength(false, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }

            return TdsOperationStatus.Done;
        }

        internal ulong PlpBytesLeft(TdsParserStateObject stateObj)
        {
            if ((stateObj._longlen != 0) && (stateObj._longlenleft == 0))
            {
                stateObj.ReadPlpLength(false);
            }

            return stateObj._longlenleft;
        }

        internal TdsOperationStatus TryPlpBytesLeft(TdsParserStateObject stateObj, out ulong left)
        {
            if ((stateObj._longlen != 0) && (stateObj._longlenleft == 0))
            {
                TdsOperationStatus result = stateObj.TryReadPlpLength(false, out left);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            left = stateObj._longlenleft;
            return TdsOperationStatus.Done;
        }

        private const ulong _indeterminateSize = 0xffffffffffffffff;        // Represents unknown size

        internal ulong PlpBytesTotalLength(TdsParserStateObject stateObj)
        {
            if (stateObj._longlen == TdsEnums.SQL_PLP_UNKNOWNLEN)
            {
                return _indeterminateSize;
            }
            else if (stateObj._longlen == TdsEnums.SQL_PLP_NULL)
            {
                return 0;
            }

            return stateObj._longlen;
        }

        const string StateTraceFormatString = "\n\t"
                                        + "         _physicalStateObj = {0}\n\t"
                                        + "         _pMarsPhysicalConObj = {1}\n\t"
                                        + "         _state = {2}\n\t"
                                        + "         _server = {3}\n\t"
                                        + "         _fResetConnection = {4}\n\t"
                                        + "         _defaultCollation = {5}\n\t"
                                        + "         _defaultCodePage = {6}\n\t"
                                        + "         _defaultLCID = {7}\n\t"
                                        + "         _defaultEncoding = {8}\n\t"
                                        + "         _encryptionOption = {9}\n\t"
                                        + "         _currentTransaction = {10}\n\t"
                                        + "         _pendingTransaction = {11}\n\t"
                                        + "         _retainedTransactionId = {12}\n\t"
                                        + "         _nonTransactedOpenResultCount = {13}\n\t"
                                        + "         _connHandler = {14}\n\t"
                                        + "         _fMARS = {15}\n\t"
                                        + "         _sessionPool = {16}\n\t"
                                        + "         _errors = {17}\n\t"
                                        + "         _warnings = {18}\n\t"
                                        + "         _attentionErrors = {19}\n\t"
                                        + "         _attentionWarnings = {20}\n\t"
                                        + "         _statistics = {21}\n\t"
                                        + "         _statisticsIsInTransaction = {22}\n\t"
                                        + "         _fPreserveTransaction = {23}\n\t"
                                        + "         _multiSubnetFailover = {24}\n\t"
                                        + "         _transparentNetworkIPResolution = {25}"
                                        ;
        internal string TraceString()
        {
            return string.Format(/*IFormatProvider*/ null,
                            StateTraceFormatString,
                            _physicalStateObj == null ? "(null)" : _physicalStateObj.ObjectID.ToString((IFormatProvider)null),
                            _pMarsPhysicalConObj == null ? "(null)" : _pMarsPhysicalConObj.ObjectID.ToString((IFormatProvider)null),
                            _state,
                            _server,
                            _fResetConnection ? bool.TrueString : bool.FalseString,
                            _defaultCollation == null ? "(null)" : _defaultCollation.TraceString(),
                            _defaultCodePage,
                            _defaultLCID,
                            TraceObjectClass(_defaultEncoding),
                            _encryptionOption,
                            _currentTransaction == null ? "(null)" : _currentTransaction.TraceString(),
                            _pendingTransaction == null ? "(null)" : _pendingTransaction.TraceString(),
                            _retainedTransactionId,
                            _nonTransactedOpenResultCount,
                            _connHandler == null ? "(null)" : _connHandler.ObjectID.ToString((IFormatProvider)null),
                            _fMARS ? bool.TrueString : bool.FalseString,
                            _sessionPool == null ? "(null)" : _sessionPool.TraceString(),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.ErrorCount.ToString((IFormatProvider)null),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.WarningCount.ToString((IFormatProvider)null),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.PreAttentionErrorCount.ToString((IFormatProvider)null),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.PreAttentionWarningCount.ToString((IFormatProvider)null),
                            _statistics == null ? bool.TrueString : bool.FalseString,
                            _statisticsIsInTransaction ? bool.TrueString : bool.FalseString,
                            _fPreserveTransaction ? bool.TrueString : bool.FalseString,
                            _connHandler == null ? "(null)" : _connHandler.MultiSubnetFailover.ToString((IFormatProvider)null),
#if NETFRAMEWORK
                           _connHandler == null ? "(null)" : _connHandler.ConnectionOptions.TransparentNetworkIPResolution.ToString((IFormatProvider)null));
#else
                           _connHandler == null ? "(null)" : bool.FalseString);
#endif
        }

        private string TraceObjectClass(object instance)
        {
            if (instance == null)
            {
                return "(null)";
            }
            else
            {
                return instance.GetType().ToString();
            }
        }
    }    // tdsparser
}//namespace
