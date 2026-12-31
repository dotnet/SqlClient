// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies parameter coercion remains separate from vector reader projections.</summary>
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
    /// Ensures an enumerable with no records produces metadata without fields and the shared
    /// empty peek-ahead value, which tells the parser to send the parameter as a default.
    /// </summary>
    [Fact]
    public void MetaDataForSmi_EmptyEnumerable_ReturnsEmptyPeekAhead()
    {
        // Arrange
        SqlParameter parameter = new("@tvp", SqlDbType.Structured) { Value = NoRecords() };

        // The command validates each parameter, which resolves its type, before writing it
        parameter.Validate(0, isCommandProc: true);

        // Act
        SmiParameterMetaData metaData = parameter.MetaDataForSmi(out ParameterPeekAheadValue peekAhead);

        // Assert
        Assert.Same(ParameterPeekAheadValue.Empty, peekAhead);
        Assert.True(peekAhead.IsEmpty);
        Assert.Null(peekAhead.FirstRecord);
        Assert.Empty(metaData.FieldMetaData);
    }

    /// <summary>
    /// Ensures an enumerable with records is not mistaken for an empty one: the peeked record is
    /// kept so it can be sent, and its columns become the metadata.
    /// </summary>
    [Fact]
    public void MetaDataForSmi_EnumerableWithRecord_ReturnsFirstRecord()
    {
        // Arrange
        SqlDataRecord record = new(new SqlMetaData("c1", SqlDbType.Int));
        SqlParameter parameter = new("@tvp", SqlDbType.Structured) { Value = new List<SqlDataRecord> { record } };

        // The command validates each parameter, which resolves its type, before writing it
        parameter.Validate(0, isCommandProc: true);

        // Act
        SmiParameterMetaData metaData = parameter.MetaDataForSmi(out ParameterPeekAheadValue peekAhead);

        // Assert
        Assert.False(peekAhead.IsEmpty);
        Assert.Same(record, peekAhead.FirstRecord);
        Assert.Single(metaData.FieldMetaData);
    }

    /// <summary>
    /// Ensures a record without columns is still rejected, since it cannot describe a table type.
    /// </summary>
    [Fact]
    public void MetaDataForSmi_EnumerableWithColumnlessRecord_ThrowsArgumentException()
    {
        // Arrange
        SqlParameter parameter = new("@tvp", SqlDbType.Structured)
        {
            Value = new List<SqlDataRecord> { new SqlDataRecord() }
        };

        // The command validates each parameter, which resolves its type, before writing it
        parameter.Validate(0, isCommandProc: true);

        // Act
        Action action = () => parameter.MetaDataForSmi(out _);

        // Assert
        Assert.Throws<ArgumentException>(action);
    }

    /// <summary>Returns an iterator that yields no records.</summary>
    /// <returns>An empty sequence of records.</returns>
    private static IEnumerable<SqlDataRecord> NoRecords()
    {
        yield break;
    }
}
