// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Text;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.SqlServer.TDS;
using Microsoft.SqlServer.TDS.EndPoint;
using Microsoft.SqlServer.TDS.Servers;
using Microsoft.SqlServer.TDS.SQLBatch;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities;

/// <summary>Supplies legacy LOB responses spanning many packets without an installed SQL Server.</summary>
internal sealed class ValueMaterializationServer : QueryEngine
{
    private readonly byte _type;
    private readonly byte[]? _payload;
    private readonly Action? _onPrefixWritten;
    private readonly Action? _onMiddleWritten;
    private readonly int? _declaredLength;

    internal ValueMaterializationServer(TdsServerArguments arguments, byte type, byte[]? payload, Action? onPrefixWritten = null, Action? onMiddleWritten = null, int? declaredLength = null)
        : base(arguments)
    {
        _type = type;
        _payload = payload;
        _onPrefixWritten = onPrefixWritten;
        _onMiddleWritten = onMiddleWritten;
        _declaredLength = declaredLength;
    }

    /// <summary>Replaces SELECT payload with a LOB and an integer sentinel to check value boundaries.</summary>
    /// <param name="session">The connected session.</param>
    /// <param name="batchRequest">The SQL batch.</param>
    /// <returns>The requested row, or the ordinary query response for connection reuse checks.</returns>
    protected override TDSMessageCollection CreateQueryResponse(ITDSServerSession session, TDSSQLBatchToken batchRequest)
    {
        TDSMessageCollection response = base.CreateQueryResponse(session, batchRequest);
        if (batchRequest.Text == "SELECT payload")
        {
            response[0].Clear();
            response[0].Add(new ValueToken(_type, _payload, _onPrefixWritten, _onMiddleWritten, _declaredLength));
        }
        return response;
    }

    /// <summary>Writes public TDS 7.4 metadata, one row and DONE, including legacy text-pointer framing.</summary>
    private sealed class ValueToken : TDSPacketToken
    {
        private readonly byte _type;
        private readonly byte[]? _payload;
        private readonly Action? _onPrefixWritten;
        private readonly Action? _onMiddleWritten;
        private readonly int? _declaredLength;

        internal ValueToken(byte type, byte[]? payload, Action? onPrefixWritten, Action? onMiddleWritten, int? declaredLength)
        {
            _type = type;
            _payload = payload;
            _onPrefixWritten = onPrefixWritten;
            _onMiddleWritten = onMiddleWritten;
            _declaredLength = declaredLength;
        }

        public override bool Inflate(Stream source) => throw new NotSupportedException();

        public override void Deflate(Stream destination)
        {
            using BinaryWriter writer = new(destination, Encoding.Unicode, leaveOpen: true);
            writer.Write((byte)0x81); // COLMETADATA
            writer.Write((ushort)2);
            writer.Write(0u);
            writer.Write((ushort)1);
            writer.Write(_type);
            writer.Write(int.MaxValue);
            if (_type != TdsEnums.SQLIMAGE)
            {
                writer.Write(0x00000409u); // en-US collation
                writer.Write((byte)52);
            }
            writer.Write((byte)0); // No table-name parts
            writer.Write((byte)1);
            writer.Write((ushort)'v');
            writer.Write(0u);
            writer.Write((ushort)0);
            writer.Write((byte)TdsEnums.SQLINT4);
            writer.Write((byte)1);
            writer.Write((ushort)'s');

            writer.Write((byte)0xD1); // ROW
            writer.Write((byte)(_payload == null ? 0 : 1));
            if (_payload != null)
            {
                writer.Write((byte)0);
                writer.Write(0L); // Timestamp
                writer.Write(_declaredLength ?? _payload.Length);
                int prefixLength = Math.Min(4096, _payload.Length);
                writer.Write(_payload, 0, prefixLength);
                _onPrefixWritten?.Invoke();
                int middleLength = Math.Min(4096, _payload.Length - prefixLength);
                writer.Write(_payload, prefixLength, middleLength);
                _onMiddleWritten?.Invoke();
                writer.Write(_payload, prefixLength + middleLength, _payload.Length - prefixLength - middleLength);
            }
            writer.Write(42);
            writer.Write((byte)0xFD); // DONE
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write(0L);
        }
    }
}
