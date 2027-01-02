// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient.Parser;
using Xunit;

#nullable enable

namespace Microsoft.Data.SqlClient.UnitTests.Parser;

/// <summary>Verifies how the parser turns parameter values into bytes.</summary>
public sealed class TdsParserTests : IDisposable
{
    private readonly TdsParser _parser = new(false, false);

    /// <summary>Releases the parser state after each test.</summary>
    public void Dispose() => _parser._physicalStateObj.Dispose();

    /// <summary>
    /// The plaintext that Always Encrypted encrypts must hold only the requested part of the
    /// memory. The server cannot detect wrong plaintext, so it would be stored silently.
    /// </summary>
    [Fact]
    public void SerializeUnencryptedValue_MemoryWithOffset_ReturnsSelectedBytes()
    {
        // Arrange
        ReadOnlyMemory<byte> value = new(new byte[] { 1, 2, 3, 4, 5, 6 }, 1, 4);
        MetaType type = MetaType.GetMetaTypeFromSqlDbType(SqlDbType.VarBinary, false);
        // The method is private, and reaching it otherwise needs a server with encryption keys.
        MethodInfo method = typeof(TdsParser).GetMethod(
            "SerializeUnencryptedValue", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Act
        object? result = method.Invoke(
            _parser,
            new object[]
            {
                value, type, (byte)0, 2, 1, false, (byte)1, _parser._physicalStateObj
            });

        // Assert
        Assert.Equal(new byte[] { 3, 4 }, Assert.IsType<byte[]>(result));
    }
}
