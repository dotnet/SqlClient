// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Microsoft.SqlServer.TDS.EndPoint
{
    /// <summary>
    /// Server that talks TDS
    /// </summary>
    public class TDSServerEndPoint : ServerEndPointHandler<TDSServerEndPointConnection>
    {
        /// <summary>
        /// Indicates that the scenario expects authentication to fail during TLS negotiation.
        /// </summary>
        public bool ExpectTlsHandshakeFailure { get; set; }

        /// <summary>
        /// Runs the TLS handshake before any TDS traffic, as TDS 8 strict encryption does.
        /// </summary>
        public bool TlsFirst { get; set; }

        public TDSServerEndPoint(ITDSServer server)
            : base(server)
        {
        }

        public override TDSServerEndPointConnection CreateConnection(TcpClient newConnection)
        {
            return new TDSServerEndPointConnection(TDSServer, newConnection)
            {
                ExpectTlsHandshakeFailure = ExpectTlsHandshakeFailure,
                TlsFirst = TlsFirst
            };
        }
    }

    /// <summary>
    /// General server handler
    /// </summary>
    public abstract class ServerEndPointHandler<T> : IDisposable
        where T : ServerEndPointConnection
    {
        /// <summary>
        /// Gets/Sets the event log for the proxy server
        /// </summary>
        public TextWriter EventLog { get; set; }

        /// <summary>
        /// Server
        /// </summary>
        public ITDSServer TDSServer { get; private set; }

        /// <summary>
        /// The list of connections spawned by the server
        /// </summary>
        internal IList<T> Connections { get; set; }

        private readonly List<Exception> _errors = new List<Exception>();

        /// <summary>
        /// End-point which TDS server is listening on
        /// </summary>
        public IPEndPoint ServerEndPoint { get; set; }

        /// <summary>
        /// Gets/Sets the listener
        /// </summary>
        private TcpListener ListenerSocket { get; set; }

        /// <summary>
        /// Gets/Sets the listener thread
        /// </summary>
        private Thread ListenerThread { get; set; }

        /// <summary>
        /// Gets/Sets the flag whether the stop is requested
        /// </summary>
        internal volatile bool _stopRequested;


        /// <summary>
        /// Identifier to recognize the client of the Endpoint.
        /// </summary>
        public string EndpointName { get; set; }

        /// <summary>
        /// Initialization constructor
        /// </summary>
        /// <param name="server">TDS server instance that will process requests</param>
        public ServerEndPointHandler(ITDSServer server)
        {
            // Prepare connections container
            Connections = new List<T>();

            // Save server instance
            TDSServer = server;
        }

        /// <summary>
        /// Start the listener thread
        /// </summary>
        public void Start()
        {
            _stopRequested = false;

            // Start the server synchronously to ensure that instantiation exception is thrown (if any)
            ListenerSocket = new TcpListener(ServerEndPoint);
            ListenerSocket.Start();

            // Update ServerEndpoint with the actual address/port, e.g. if port=0 was given
            ServerEndPoint = (IPEndPoint)ListenerSocket.LocalEndpoint;

            // Initialize the listener
            ListenerThread = new Thread(new ThreadStart(_RequestListener)) { IsBackground = true };
            ListenerThread.Name = "TDS Server EndPoint Listener";
            ListenerThread.Start();

            Log($"{GetType().Name} {EndpointName} Listener Thread Started ");
        }

        /// <summary>
        /// Forcibly close every active client connection without
        /// stopping the TCP listener.  The server continues to
        /// accept new connections (e.g. reconnection attempts).
        /// </summary>
        public void DisconnectAll()
        {
            IList<T> snapshot;

            lock (Connections)
            {
                snapshot = new List<T>(Connections);
            }

            foreach (T connection in snapshot)
            {
                connection.Dispose();
            }
        }

        /// <summary>
        /// Reset only the active physical connection owning the supplied session.
        /// Unlike disposal, this can be called by that connection's protocol handler.
        /// </summary>
        public void AbortConnection(ITDSServerSession session)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            T selected = null;
            lock (Connections)
            {
                foreach (T connection in Connections)
                {
                    if (ReferenceEquals(connection.Session, session))
                    {
                        selected = connection;
                        break;
                    }
                }
            }

            if (selected == null)
            {
                throw new ArgumentException("The session has no active connection on this endpoint.", nameof(session));
            }

            selected.Abort();
        }

        /// <summary>
        /// Stop the listener thread
        /// </summary>
        public void Stop()
        {
            // Request the listener thread to stop
            _stopRequested = true;

            // Stop the listener socket first so the blocking AcceptTcpClient call
            // in the listener thread is interrupted and the thread can exit.
            if (ListenerSocket != null)
            {
                ListenerSocket.Stop();
            }

            // If server failed to start there is no thread to join
            if (ListenerThread != null)
            {
                // Wait for termination
                ListenerThread.Join();
            }

            // A copy of the list of connections to avoid locking
            IList<T> unlockedConnections = new List<T>();

            // Synchronize access to connections collection
            lock (Connections)
            {
                // Iterate over all connections and copy into the local list
                foreach (T connection in Connections)
                {
                    unlockedConnections.Add(connection);
                }
            }

            // Iterate over all connections and request each one to stop
            foreach (T connection in unlockedConnections)
            {
                try
                {
                    connection.Dispose();
                }
                catch (Exception ex)
                {
                    lock (Connections)
                    {
                        _errors.Add(ex);
                    }
                }
            }

            // Release the listener socket reference
            ListenerSocket = null;

            lock (Connections)
            {
                if (_errors.Count != 0)
                {
                    Exception[] errors = _errors.ToArray();
                    _errors.Clear();
                    throw new AggregateException("TDS server failed.", errors);
                }
            }
        }

        public void Dispose()
        {
            // Stop the listener
            Stop();
        }

        /// <summary>
        /// Processes all incoming requests
        /// </summary>
        private void _RequestListener()
        {
            try
            {
                // Accept connections as long as a stop request is not posted
                while (!_stopRequested)
                {
                    TcpClient newConnection;

                    try
                    {
                        // Async accept releases the socket handle while waiting, so Stop()
                        // can close it on Unix as well as Windows.
                        newConnection = ListenerSocket.AcceptTcpClientAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception)
                    {
                        // AcceptTcpClient throws when the listener is stopped during
                        // shutdown; exit the loop in that case.
                        if (_stopRequested)
                        {
                            break;
                        }

                        throw;
                    }

                    try
                    {
                        // Create a new connection
                        T connection = CreateConnection(newConnection);

                        // Assign a log
                        connection.EventLog = EventLog;

                        // Subscribe for notifications
                        connection.OnConnectionClosed += new ConnectionClosedEventHandler(_OnConnectionClosed);

                        // Synchronize access to connections collection
                        lock (Connections)
                        {
                            // Register a new connection
                            Connections.Add(connection);
                        }

                        connection.Start();
                    }
                    catch (Exception ex)
                    {
                        Log(ex.ToString());
                        lock (Connections)
                        {
                            _errors.Add(ex);
                        }

                        // Construction may have failed before registration.
                        try
                        {
                            newConnection?.Dispose();
                        }
                        catch (Exception disposeEx)
                        {
                            Log(disposeEx.ToString());
                            lock (Connections)
                            {
                                _errors.Add(disposeEx);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log(ex.ToString());
                lock (Connections)
                {
                    _errors.Add(ex);
                }
            }
        }

        /// <summary>
        /// Creates a new connection handler for the given TCP connection
        /// </summary>
        public abstract T CreateConnection(TcpClient newConnection);

        /// <summary>
        /// Event handler for client connection termination
        /// </summary>
        private void _OnConnectionClosed(object sender, EventArgs e)
        {
            // Synchronize access to connection collection
            lock (Connections)
            {
                T connection = (T)sender;
                if (connection.ProcessingException != null)
                {
                    _errors.Add(connection.ProcessingException);
                }
                // Remove the existing connection from the list
                Connections.Remove(connection);
                try
                {
                    Log($"{GetType().Name} {EndpointName} Connection Closed");
                }
                catch (Exception ex)
                {
                    _errors.Add(ex);
                }
            }
        }

        /// <summary>
        /// Write a string to the log
        /// </summary>
        internal void Log(string text, params object[] args)
        {
            if (EventLog != null)
            {
                EventLog.WriteLine(text, args);
            }
        }
    }
}
