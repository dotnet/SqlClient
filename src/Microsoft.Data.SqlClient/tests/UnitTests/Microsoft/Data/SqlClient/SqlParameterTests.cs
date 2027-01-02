// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.SqlTypes;
using System.Runtime.InteropServices;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlTypes;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies parameter type inference, sizing and value coercion.</summary>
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

    /// <summary>Supplies every binary destination with both memory types.</summary>
    public static TheoryData<SqlDbType, object> BinaryMemoryInputs
    {
        get
        {
            TheoryData<SqlDbType, object> data = new();
            foreach (SqlDbType destination in new[]
            {
                SqlDbType.Binary, SqlDbType.VarBinary, SqlDbType.Image
            })
            {
                data.Add(destination, new Memory<byte>(s_backingArray, 1, 3));
                data.Add(destination, new ReadOnlyMemory<byte>(s_backingArray, 1, 3));
            }
            return data;
        }
    }

    /// <summary>Supplies both memory types over the same slice.</summary>
    public static TheoryData<object> MemoryInputs => new()
    {
        new Memory<byte>(s_backingArray, 1, 3),
        new ReadOnlyMemory<byte>(s_backingArray, 1, 3)
    };

    private static readonly byte[] s_backingArray = { 1, 2, 3, 4, 5 };

    /// <summary>
    /// Binary destinations keep referring to the caller's buffer, since avoiding the copy is the
    /// reason to pass memory instead of an array.
    /// </summary>
    /// <param name="destination">The binary parameter type.</param>
    /// <param name="value">The memory value.</param>
    [Theory]
    [MemberData(nameof(BinaryMemoryInputs), DisableDiscoveryEnumeration = true)]
    public void CoerceValue_MemoryToBinary_ReferencesCallerBuffer(
        SqlDbType destination, object value)
    {
        // Arrange
        MetaType type = MetaType.GetMetaTypeFromSqlDbType(destination, false);

        // Act
        object result = SqlParameter.CoerceValue(value, type, out bool isDataFeed, out _);

        // Assert
        Assert.False(isDataFeed);
        ReadOnlyMemory<byte> memory = Assert.IsType<ReadOnlyMemory<byte>>(result);
        Assert.True(MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment));
        Assert.Same(s_backingArray, segment.Array);
        Assert.Equal(1, segment.Offset);
        Assert.Equal(3, segment.Count);
    }

    /// <summary>Memory is only a carrier for binary data, so other destinations reject it.</summary>
    /// <param name="destination">The parameter type that cannot hold raw binary data.</param>
    [Theory]
    [InlineData(SqlDbType.VarChar)]
    [InlineData(SqlDbType.Int)]
    [InlineData(SqlDbTypeExtensions.Vector)]
    public void CoerceValue_MemoryToNonBinary_ThrowsInvalidCastException(SqlDbType destination)
    {
        // Arrange
        MetaType type = MetaType.GetMetaTypeFromSqlDbType(destination, false);
        object value = new ReadOnlyMemory<byte>(s_backingArray);

        // Act
        Action action = () => SqlParameter.CoerceValue(value, type, out _, out _);

        // Assert
        Assert.Throws<InvalidCastException>(action);
    }

    /// <summary>Memory values infer the same parameter type as byte arrays.</summary>
    /// <param name="value">The memory value.</param>
    [Theory]
    [MemberData(nameof(MemoryInputs), DisableDiscoveryEnumeration = true)]
    public void SqlDbType_MemoryValue_InfersVarBinary(object value)
    {
        // Arrange
        SqlParameter parameter = new("@p", value);

        // Act
        SqlDbType result = parameter.SqlDbType;

        // Assert
        Assert.Equal(SqlDbType.VarBinary, result);
    }

    /// <summary>SqlValue exposes the selected bytes as it does for byte arrays.</summary>
    /// <param name="value">The memory value.</param>
    [Theory]
    [MemberData(nameof(MemoryInputs), DisableDiscoveryEnumeration = true)]
    public void SqlValue_MemoryValue_ReturnsSliceAsSqlBinary(object value)
    {
        // Arrange
        SqlParameter parameter = new("@p", value);

        // Act
        object result = parameter.SqlValue;

        // Assert
        Assert.Equal(new byte[] { 2, 3, 4 }, Assert.IsType<SqlBinary>(result).Value);
    }

    /// <summary>Empty memory is an empty SqlBinary, not a null one.</summary>
    [Fact]
    public void SqlValue_DefaultMemory_ReturnsEmptySqlBinary()
    {
        // Arrange
        SqlParameter parameter = new("@p", default(ReadOnlyMemory<byte>));

        // Act
        object result = parameter.SqlValue;

        // Assert
        SqlBinary binary = Assert.IsType<SqlBinary>(result);
        Assert.False(binary.IsNull);
        Assert.Equal(0, binary.Length);
    }

    /// <summary>The inferred size is the length of the slice, not of its backing array.</summary>
    /// <param name="value">The memory value.</param>
    [Theory]
    [MemberData(nameof(MemoryInputs), DisableDiscoveryEnumeration = true)]
    public void Size_MemoryValue_ReturnsSliceLength(object value)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarBinary) { Value = value };
        // SqlCommand validates each parameter before it asks for the size.
        parameter.Validate(0, isCommandProc: false);

        // Act
        int result = parameter.Size;

        // Assert
        Assert.Equal(3, result);
        Assert.Equal(3, parameter.GetActualSize());
    }

    /// <summary>An explicit size truncates memory as it truncates a byte array.</summary>
    [Fact]
    public void GetActualSize_MemoryLongerThanSize_ReturnsSize()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarBinary, 2)
        {
            Value = new ReadOnlyMemory<byte>(s_backingArray)
        };
        // SqlCommand validates each parameter before it asks for the size.
        parameter.Validate(0, isCommandProc: false);

        // Act
        int result = parameter.GetActualSize();

        // Assert
        Assert.Equal(2, result);
    }

    /// <summary>Empty memory is a zero-length value and must not turn into NULL.</summary>
    [Fact]
    public void GetActualSize_DefaultMemory_IsEmptyAndNotNull()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarBinary)
        {
            Value = default(ReadOnlyMemory<byte>)
        };
        // SqlCommand validates each parameter before it asks for the size.
        parameter.Validate(0, isCommandProc: false);

        // Act
        int result = parameter.GetActualSize();

        // Assert
        Assert.Equal(0, result);
        Assert.False(parameter.IsNull);
    }

    /// <summary>A variant can hold at most 8000 bytes, whichever type carries them.</summary>
    [Fact]
    public void GetActualSize_OversizedMemoryInVariant_ThrowsInvalidOperationException()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.Variant)
        {
            Value = new ReadOnlyMemory<byte>(new byte[TdsEnums.TYPE_SIZE_LIMIT + 1])
        };
        // SqlCommand validates each parameter before it asks for the size.
        parameter.Validate(0, isCommandProc: false);

        // Act
        Action action = () => parameter.GetActualSize();

        // Assert
        Assert.Throws<InvalidOperationException>(action);
    }
}
