// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.Data.SqlClient.Parser;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies non-PLP value materialization length bounds.</summary>
public class TdsParserStateObjectTests
{
#if NET
    /// <summary>Valid non-PLP lengths produce one exact-sized value buffer.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    public void TryReadByteArrayWithContinue_ValidLength_ReturnsExactSizedBuffer(int length)
    {
        // Arrange
        TdsParserStateObject state = new TdsParser(false, false)._physicalStateObj;
        byte[] payload = new byte[length];
        state.SetBuffer(payload, 0, payload.Length);
        state._inBytesPacket = payload.Length;

        // Act
        TdsOperationStatus result;
        byte[]? value = null;
        try
        {
            result = state.TryReadByteArrayWithContinue(length, false, out value);
        }
        finally
        {
            state.Dispose();
        }

        // Assert
        Assert.Equal(TdsOperationStatus.Done, result);
        Assert.Equal(length, Assert.IsType<byte[]>(value).Length);
    }

    /// <summary>A negative non-PLP length is malformed TDS data and cannot represent an empty value.</summary>
    [Fact]
    public void TryReadByteArrayWithContinue_NegativeLength_ThrowsParsingError()
    {
        // Arrange
        TdsParserStateObject state = new TdsParser(false, false)._physicalStateObj;

        // Act
        Exception? error = Record.Exception(() => state.TryReadByteArrayWithContinue(-1, false, out _));
        state.Dispose();

        // Assert
        InvalidOperationException exception = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("Error state: 18", exception.Message);
        Assert.Contains("Length: -1", exception.Message);
    }

#endif
}
