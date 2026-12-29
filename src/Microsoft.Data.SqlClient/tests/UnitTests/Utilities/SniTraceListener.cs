// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities
{
    /// <summary>
    /// Enables the driver's SNI trace keyword and captures trace messages containing a fragment.
    /// Enabling the keyword makes trace formatting run, so malformed format strings throw.
    /// </summary>
    internal sealed class SniTraceListener : EventListener
    {
        private const string EventSourceName = "Microsoft.Data.SqlClient.EventSource";
        private const EventKeywords SniTraceKeyword = (EventKeywords)2048;

        private readonly ConcurrentQueue<string> _messages = new();
        private readonly string _fragment;

        public SniTraceListener(string fragment)
        {
            _fragment = fragment;
        }

        /// <summary>Returns a thread-safe snapshot of the captured messages.</summary>
        public string[] Messages => _messages.ToArray();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == EventSourceName)
            {
                EnableEvents(eventSource, EventLevel.Informational, SniTraceKeyword);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventSource.Name != EventSourceName || eventData.Payload is null)
            {
                return;
            }

            foreach (object? payload in eventData.Payload)
            {
                // _fragment is null while the base constructor replays existing event sources.
                if (payload is string message && _fragment is not null &&
                    message.IndexOf(_fragment, StringComparison.Ordinal) >= 0)
                {
                    _messages.Enqueue(message);
                }
            }
        }
    }
}
