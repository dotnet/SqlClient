// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Text;
using Microsoft.Data.SqlClient.Parser;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies that value buffering follows received data rather than declared lengths.</summary>
public class TdsParserStateObjectTests
{
#if NET
    /// <summary>A truncated value must not allocate its full declared payload before the read fails.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    public void TryReadByteArrayWithContinue_TruncatedValue_DoesNotAllocateDeclaredLength(int available)
    {
        // Arrange
        TdsParserStateObject state = new TdsParser(false, false)._physicalStateObj;
        state.SetBuffer(new byte[available], 0, available);
        state._inBytesPacket = available;
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        Exception? error;
        try
        {
            error = Record.Exception(() => state.TryReadByteArrayWithContinue(8 * 1024 * 1024, false, out _));
        }
        finally
        {
            state.Dispose();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.True(allocated < 1024 * 1024, $"Truncated value allocated {allocated} bytes.");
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

    /// <summary>Encoded legacy text must use the same bounded buffering as binary values.</summary>
    [Fact]
    public void TryReadStringWithEncoding_TruncatedValue_DoesNotAllocateDeclaredLength()
    {
        // Arrange
        TdsParserStateObject state = new TdsParser(false, false)._physicalStateObj;
        state.SetBuffer(new byte[1], 0, 1);
        state._inBytesPacket = 1;
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        Exception? error;
        try
        {
            error = Record.Exception(() => state.TryReadStringWithEncoding(
                8 * 1024 * 1024, Encoding.UTF8, false, out _));
        }
        finally
        {
            state.Dispose();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.True(allocated < 1024 * 1024, $"Truncated text allocated {allocated} bytes.");
    }
#endif
}
