// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities
{
    /// <summary>
    /// Captures only the no-TLS pre-login diagnostic using the driver's existing Trace keyword.
    /// </summary>
    internal sealed class PreLoginEncryptionTraceListener : EventListener
    {
        private readonly ConcurrentQueue<string> _messages = new();

        /// <summary>Returns a thread-safe snapshot of the captured diagnostics.</summary>
        public string[] Messages => _messages.ToArray();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft.Data.SqlClient.EventSource")
            {
                EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)2);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventSource.Name != "Microsoft.Data.SqlClient.EventSource" ||
                eventData.Payload is null)
            {
                return;
            }

            foreach (object? payload in eventData.Payload)
            {
                if (payload is string message &&
                    message.IndexOf("No TLS was negotiated. PreLogin encryption option present:",
                        StringComparison.Ordinal) >= 0)
                {
                    _messages.Enqueue(message);
                }
            }
        }
    }
}
