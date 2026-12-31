// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.SqlTypes;
using System.Reflection;
using System.Text;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies parameter metadata sizing and value coercion.</summary>
public sealed class SqlParameterTests
{
    /// <summary>Checks the encrypted metadata entry point uses UTF-8 bytes while preserving character-based Size.</summary>
    [Theory]
    [InlineData(4000, 0, false)]
    [InlineData(4001, 0, true)]
    [InlineData(4000, 8000, false)]
    [InlineData(4001, 8000, true)]
    [InlineData(4001, 4000, false)]
    [InlineData(4001, -1, true)]
    public void GetMetadataForTypeInfo_Utf8Value_UsesEncodedByteLength(
        int count, int size, bool expectMax)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, size)
        {
            Value = new string('\u00e9', count)
        };
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.UTF8);
        int expectedBytes = (size > 0 ? Math.Min(size, count) : count) * 2;

        // Act
        SmiParameterMetaData metadata = parameter.GetMetadataForTypeInfo(parser);

        // Assert
        Assert.Equal(SqlDbType.VarChar, metadata.SqlDbType);
        Assert.Equal(expectMax, parameter.InternalMetaType.IsPlp);
        Assert.Equal(expectMax ? -1L : Math.Max(parameter.Size, expectedBytes), metadata.MaxLength);
        Assert.Equal(size != 0 ? size : count, parameter.Size);
    }

    /// <summary>SqlChars offsets must select the same payload slice for metadata and serialization.</summary>
    [Theory]
    [InlineData(4000, false)]
    [InlineData(4001, true)]
    public void GetMetadataForTypeInfo_SqlCharsWithOffset_UsesTransmittedSlice(int count, bool expectMax)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar)
        {
            Value = new SqlChars(("a" + new string('\u00e9', count)).ToCharArray()),
            Offset = 1
        };
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.UTF8);

        // Act
        SmiParameterMetaData metadata = parameter.GetMetadataForTypeInfo(parser);

        // Assert
        Assert.Equal(expectMax ? -1L : 8000L, metadata.MaxLength);
        Assert.Equal(expectMax, parameter.InternalMetaType.IsPlp);
        Assert.Equal(count, parameter.GetActualSize());
    }

    /// <summary>Supplies CLR and SQL strings whose UTF-8 payload exceeds the bounded ANSI limit.</summary>
    public static TheoryData<SqlDbType, object> PromotedAnsiValues => new()
    {
        { SqlDbType.Char, new string('\u00e9', 4001) },
        { SqlDbType.Char, new SqlString(new string('\u00e9', 4001)) },
        { SqlDbType.VarChar, new string('\u00e9', 4001) },
        { SqlDbType.VarChar, new SqlString(new string('\u00e9', 4001)) }
    };

    /// <summary>Preserves MAX metadata when declaration building has already promoted the parameter.</summary>
    [Theory]
    [MemberData(nameof(PromotedAnsiValues))]
    public void GetMetadataForTypeInfo_AfterBuildParamList_PreservesMax(SqlDbType sqlDbType, object value)
    {
        // Arrange
        // Build the declaration first to reproduce metadata reuse after byte-based promotion.
        SqlParameter parameter = new("@p", sqlDbType, 8000) { Value = value };
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.UTF8);
        using SqlCommand command = new();
        command.Parameters.Add(parameter);
        string declaration = (string)typeof(SqlCommand).GetMethod("BuildParamList",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(command,
                new object[] { parser, command.Parameters, false })!;

        // Act
        SmiParameterMetaData metadata = parameter.GetMetadataForTypeInfo(parser);

        // Assert
        Assert.Contains("@p varchar(max)", declaration);
        Assert.Equal(SqlDbType.VarChar, metadata.SqlDbType);
        Assert.Equal(-1L, metadata.MaxLength);
    }

    /// <summary>Single-byte connections retain bounded metadata for values that only exceed UTF-8's limit.</summary>
    [Fact]
    public void GetMetadataForTypeInfo_SingleByteEncoding_DoesNotPromote()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar)
        {
            Value = new string('\u00e9', 4001)
        };
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.GetEncoding(28591));

        // Act
        SmiParameterMetaData metadata = parameter.GetMetadataForTypeInfo(parser);

        // Assert
        Assert.False(parameter.InternalMetaType.IsPlp);
        Assert.Equal(4001L, metadata.MaxLength);
    }

    /// <summary>Supplies CLR and SQL nulls for input metadata without string conversion.</summary>
    public static TheoryData<object> NullAnsiValues => new()
    {
        DBNull.Value,
        SqlString.Null
    };

    /// <summary>Null inputs preserve bounded metadata without requiring conversion to an ANSI string.</summary>
    [Theory]
    [MemberData(nameof(NullAnsiValues))]
    public void GetMetadataForTypeInfo_NullInputValue_UsesDeclaredCapacity(object value)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 8000) { Value = value };
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.UTF8);

        // Act
        SmiParameterMetaData metadata = parameter.GetMetadataForTypeInfo(parser);

        // Assert
        Assert.Equal(8000L, metadata.MaxLength);
        Assert.False(parameter.InternalMetaType.IsPlp);
    }

    /// <summary>
    /// Input/output values can promote metadata; output-only metadata keeps its capacity.
    /// </summary>
    [Theory]
    [InlineData(ParameterDirection.Output, 8000, 8000L)]
    [InlineData(ParameterDirection.InputOutput, 8000, -1L)]
    [InlineData(ParameterDirection.Output, -1, -1L)]
    [InlineData(ParameterDirection.InputOutput, -1, -1L)]
    public void GetMetadataForTypeInfo_MultibyteOutputValue_UsesExpectedByteCapacity(
        ParameterDirection direction, int size, long expectedLength)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, size)
        {
            Direction = direction,
            Offset = 1,
            Value = "a" + new string('\u00e9', 4001)
        };
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.UTF8);

        // Act
        SmiParameterMetaData metadata = parameter.GetMetadataForTypeInfo(parser);

        // Assert
        Assert.Equal(expectedLength, metadata.MaxLength);
        Assert.Equal(expectedLength == -1, parameter.InternalMetaType.IsPlp);
        Assert.Equal(size, parameter.Size);
    }

    /// <summary>Null values preserve the declared bounded or MAX output capacity.</summary>
    [Theory]
    [InlineData(ParameterDirection.Output, 8000)]
    [InlineData(ParameterDirection.InputOutput, 8000)]
    [InlineData(ParameterDirection.Output, -1)]
    [InlineData(ParameterDirection.InputOutput, -1)]
    public void GetMetadataForTypeInfo_NullOutputValue_UsesDeclaredCapacity(
        ParameterDirection direction, int size)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, size)
        {
            Direction = direction,
            Offset = 1,
            Value = DBNull.Value
        };
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.UTF8);

        // Act
        SmiParameterMetaData metadata = parameter.GetMetadataForTypeInfo(parser);

        // Assert
        Assert.Equal(size, metadata.MaxLength);
        Assert.Equal(size == -1, parameter.InternalMetaType.IsPlp);
        Assert.Equal(size, parameter.Size);
    }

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
}
