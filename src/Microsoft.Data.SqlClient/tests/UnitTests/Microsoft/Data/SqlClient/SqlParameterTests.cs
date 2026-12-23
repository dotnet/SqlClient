// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.SqlTypes;
using Microsoft.Data.SqlTypes;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies parameter coercion remains separate from vector reader projections, and that binary
/// parameter sizes account for the offset.
/// </summary>
public sealed class SqlParameterTests
{
    /// <summary>Supplies each native vector type and unsupported text parameter destination.</summary>
    public static TheoryData<SqlDbType, object> NativeVectorTextInputs
    {
        get
        {
            TheoryData<SqlDbType, object> data = new();
            foreach (SqlDbType destination in new[]
            {
                SqlDbType.VarChar, SqlDbType.NVarChar, SqlDbTypeExtensions.Json
            })
            {
                data.Add(destination, new SqlVector<float>(new[] { 1.5f }));
                #if NET
                data.Add(destination, new SqlVector<Half>(new[] { (Half)1.5f }));
                #endif
            }
            return data;
        }
    }

    /// <summary>Rejects typed vectors instead of implicitly serializing them for text parameters.</summary>
    /// <param name="destination">The text parameter type.</param>
    /// <param name="value">The native vector value.</param>
    [Theory]
    [MemberData(nameof(NativeVectorTextInputs))]
    public void CoerceValue_NativeVectorToText_ThrowsInvalidCastException(
        SqlDbType destination, object value)
    {
        // Arrange
        MetaType type = MetaType.GetMetaTypeFromSqlDbType(destination, false);

        // Act
        Action action = () => SqlParameter.CoerceValue(value, type, out _, out _, false);

        // Assert
        Assert.Throws<InvalidCastException>(action);
    }

    /// <summary>
    /// Supplies a 10-byte value in each binary representation, with an offset, a size (0 means
    /// not set) and the number of bytes that should be sent.
    /// </summary>
    public static TheoryData<SqlDbType, object, int, int, int> BinarySlices
    {
        get
        {
            TheoryData<SqlDbType, object, int, int, int> data = new();
            foreach (SqlDbType type in new[] { SqlDbType.Binary, SqlDbType.VarBinary, SqlDbType.Image })
            {
                foreach (object value in new object[] { new byte[10], new SqlBinary(new byte[10]), new SqlBytes(new byte[10]) })
                {
                    data.Add(type, value, 0, 0, 10);
                    data.Add(type, value, 1, 8, 8);
                    data.Add(type, value, 1, 0, 9);
                    data.Add(type, value, 1, -1, 9);
                    data.Add(type, value, 6, 8, 4);
                    data.Add(type, value, 10, 0, 0);
                    // An offset past the end is not clamped, so that writing the value still fails.
                    data.Add(type, value, 11, 0, 10);
                }
            }
            // sql_variant infers its size from the type of the value.
            data.Add(SqlDbType.Variant, new byte[10], 1, 0, 9);
            return data;
        }
    }

    /// <summary>
    /// The bytes sent for a binary value never run past its end, which would make the write throw.
    /// </summary>
    [Theory]
    [MemberData(nameof(BinarySlices))]
    public void GetActualSize_BinarySlice_ReturnsBytesToSend(
        SqlDbType type, object value, int offset, int size, int expected)
    {
        // Arrange
        SqlParameter parameter = new("@p", type) { Value = value, Offset = offset, Size = size };
        parameter.Validate(0, isCommandProc: false);

        // Act
        int actualSize = parameter.GetActualSize();

        // Assert
        Assert.Equal(expected, actualSize);
    }

    /// <summary>
    /// Moving the offset between executions, as client-side chunking does, recalculates the length.
    /// </summary>
    [Fact]
    public void Offset_ChangedAfterSizeIsCached_RecalculatesActualSize()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarBinary, 4) { Value = new byte[10] };
        parameter.Validate(0, isCommandProc: false);
        // The first call caches the length, as a first execution would.
        _ = parameter.GetActualSize();

        // Act
        parameter.Offset = 8;

        // Assert
        Assert.Equal(2, parameter.GetActualSize());
    }

    /// <summary>
    /// An inferred size excludes the skipped bytes. It becomes the declared length, and the server
    /// would pad a binary(n) value that is shorter than its declaration.
    /// </summary>
    [Fact]
    public void Size_NotSetWithBinaryOffset_ReturnsRemainingLength()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.Binary) { Value = new byte[10], Offset = 1 };
        parameter.Validate(0, isCommandProc: false);

        // Act
        int size = parameter.Size;
        int parameterSize = parameter.GetParameterSize();

        // Assert
        Assert.Equal(9, size);
        Assert.Equal(9, parameterSize);
    }
}
