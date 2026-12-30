// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers.Binary;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities;

/// <summary>Builds TDS response packets for tests that supply receive buffers directly.</summary>
internal static class TdsPacketTestData
{
    /// <summary>Encodes a TDS response header followed by the supplied payload.</summary>
    /// <param name="payload">The bytes after the header.</param>
    /// <param name="packetId">The packet sequence number.</param>
    /// <param name="status">The status flags in the header.</param>
    /// <returns>The complete packet.</returns>
    internal static byte[] CreateResponse(ReadOnlySpan<byte> payload, byte packetId = 1, byte status = TdsEnums.ST_EOM)
    {
        byte[] packet = new byte[TdsEnums.HEADER_LEN + payload.Length];
        packet[0] = TdsEnums.MT_TOKENS;
        packet[1] = status;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(TdsEnums.HEADER_LEN_FIELD_OFFSET), (ushort)packet.Length);
        packet[6] = packetId;
        payload.CopyTo(packet.AsSpan(TdsEnums.HEADER_LEN));
        return packet;
    }
}
