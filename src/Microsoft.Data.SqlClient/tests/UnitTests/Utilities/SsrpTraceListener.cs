// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics.Tracing;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Captures only SSRP transport diagnostics during an isolated loopback case.
/// </summary>
internal sealed class SsrpTraceListener : EventListener
{
    private readonly Action<string>? _record;

    internal SsrpTraceListener(Action<string> record)
    {
        _record = record;
        foreach (EventSource source in EventSource.GetSources())
        {
            EnableSsrp(source);
        }
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (_record is not null)
        {
            EnableSsrp(eventSource);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventId == 19 && eventData.Payload is { Count: > 0 } payload &&
            payload[0] is string message && message.Contains("SsrpClient.SendUDPRequest"))
        {
            _record?.Invoke(message);
        }
    }

    private void EnableSsrp(EventSource source)
    {
        if (source.Name == "Microsoft.Data.SqlClient.EventSource")
        {
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)2048);
        }
    }
}
