// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// Per-thread allocation counters are unavailable on .NET Framework.
#if NET
using System;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies the parser's allocation behavior independently of network I/O.
/// </summary>
public class TdsParserTests
{
    /// <summary>
    /// Writing a large JSON value must not allocate a second payload-sized UTF-8 buffer.
    /// </summary>
    [Fact]
    public void WriteBulkCopyValue_LargeJson_AvoidsPayloadSizedAllocation()
    {
        // Arrange
        string json = "[\"" + new string('a', 256 * 1024) + "\"]";
        var metadata = new TdsTypeInfo { MetaType = MetaType.s_MetaJson };
        var parser = new TdsParser(false, false) { State = TdsParserState.OpenLoggedIn };
        TdsParserStateObject state = parser._physicalStateObj;
        try
        {
            // Keep the entire framed value in memory so no packet flush needs a connection.
            state._outBuff = new byte[json.Length * 2];
            int start = state._outBytesUsed;
            parser.WriteBulkCopyValue(json, metadata, state,
                isSqlType: false, isDataFeed: false, isNull: false);
            state._outBytesUsed = start;

            // Act
            long before = GC.GetAllocatedBytesForCurrentThread();
            parser.WriteBulkCopyValue(json, metadata, state,
                isSqlType: false, isDataFeed: false, isNull: false);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // Assert
            Assert.True(state._outBytesUsed - start > json.Length);
            Assert.True(allocated < json.Length / 2, $"JSON write allocated {allocated} bytes.");
        }
        finally
        {
            // Cleanup
            state.Dispose();
        }
    }
}
#endif
