// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data.SqlTypes;
using System.Text;
using Microsoft.Data.SqlTypes;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Tests that null and non-null values assigned to the SqlBuffer round-trip correctly to their CLR and their
/// their SqlTypes representations.
/// </summary>
/// <remarks>
/// Several methods in this class are internal. This is because their parameters are of SqlBuffer.StorageType,
/// which is non-public.
/// </remarks>
public sealed class SqlBufferTest
{
    private readonly SqlBuffer _target = new();

    /// <summary>A caller modifying its JSON bytes cannot change later text or byte reads.</summary>
    [Fact]
    public void GetJsonBytes_ModifiedResult_PreservesJsonValue()
    {
        // Arrange
        const string Json = "[\"\u754C\"]";
        _target.SetToJson(Encoding.UTF8.GetBytes(Json));

        // Act
        byte[] bytes = _target.GetJsonBytes();
        bytes[0] = 0;
        string text = _target.SqlString.Value;
        byte[] afterTextRead = _target.GetJsonBytes();

        // Assert
        Assert.Equal(Json, text);
        Assert.Equal(Encoding.UTF8.GetBytes(Json), afterTextRead);
    }

    /// <summary>SQL NULL is not returned as an empty JSON document or byte array.</summary>
    [Fact]
    public void GetJsonBytes_SqlNull_ThrowsSqlNullValueException()
    {
        // Arrange
        _target.SetToNullOfType(SqlBuffer.StorageType.Json);

        // Act
        Action read = () => _target.GetJsonBytes();

        // Assert
        Assert.Throws<SqlNullValueException>(read);
    }

    /// <summary>SqlJson decodes the stored UTF-8 bytes without requiring a prior text read.</summary>
    [Fact]
    public void SqlJson_Utf8Bytes_ReturnsOriginalJson()
    {
        // Arrange
        const string Json = "[\"\u754C\"]";
        _target.SetToJson(Encoding.UTF8.GetBytes(Json));

        // Act
        string value = _target.SqlJson.Value;

        // Assert
        Assert.Equal(Json, value);
    }

    /// <summary>A SQL NULL JSON field remains null when read as SqlJson.</summary>
    [Fact]
    public void SqlJson_SqlNull_ReturnsSqlJsonNull()
    {
        // Arrange
        _target.SetToNullOfType(SqlBuffer.StorageType.Json);

        // Act
        SqlJson value = _target.SqlJson;

        // Assert
        Assert.True(value.IsNull);
    }

    /// <summary>
    /// Verifies that if a SqlBuffer is directly assigned the value of SqlGuid.Null, accessing its Guid property
    /// throws a SqlNullValueException.
    /// </summary>
    [Fact]
    public void GuidShouldThrowWhenSqlGuidNullIsSet()
    {
        _target.SqlGuid = SqlGuid.Null;

        Assert.Throws<SqlNullValueException>(() => _target.Guid);
    }

    /// <summary>
    /// Verifies that if a SqlBuffer is set to null of type Guid or SqlGuid, accessing its Guid property throws
    /// a SqlNullValueException.
    /// </summary>
    [Theory]
    [InlineData(SqlBuffer.StorageType.Guid)]
    [InlineData(SqlBuffer.StorageType.SqlGuid)]
    internal void GuidShouldThrowWhenSetToNullOfTypeIsCalled(SqlBuffer.StorageType storageType)
    {
        _target.SetToNullOfType(storageType);

        Assert.Throws<SqlNullValueException>(() => _target.Guid);
    }

    /// <summary>
    /// Verifies that the Guid property round-trips correctly.
    /// </summary>
    [Fact]
    public void GuidShouldReturnWhenGuidIsSet()
    {
        var expected = Guid.NewGuid();
        _target.Guid = expected;

        Assert.Equal(expected, _target.Guid);
    }

    /// <summary>
    /// Verifies that the SqlGuid property round-trips to the Guid property correctly.
    /// </summary>
    [Fact]
    public void GuidShouldReturnExpectedWhenSqlGuidIsSet()
    {
        var expected = Guid.NewGuid();
        _target.SqlGuid = expected;

        Assert.Equal(expected, _target.Guid);
    }

    /// <summary>
    /// Verifies that if a SqlBuffer is set to null of type Guid or SqlGuid, accessing its SqlGuid property returns
    /// SqlGuid.Null.
    /// </summary>
    [Theory]
    [InlineData(SqlBuffer.StorageType.Guid)]
    [InlineData(SqlBuffer.StorageType.SqlGuid)]
    internal void SqlGuidShouldReturnSqlNullWhenSetToNullOfTypeIsCalled(SqlBuffer.StorageType storageType)
    {
        _target.SetToNullOfType(storageType);

        Assert.Equal(SqlGuid.Null, _target.SqlGuid);
    }

    /// <summary>
    /// Verifies that if a SqlBuffer is directly assigned the value of SqlGuid.Null, accessing its SqlGuid property
    /// returns SqlGuid.Null.
    /// </summary>
    [Fact]
    public void SqlGuidShouldReturnSqlGuidNullWhenSqlGuidNullIsSet()
    {
        _target.SqlGuid = SqlGuid.Null;

        Assert.Equal(SqlGuid.Null, _target.SqlGuid);
    }
    
    /// <summary>
    /// Verifies that the Guid property round-trips to the SqlGuid property correctly.
    /// </summary>
    [Fact]
    public void SqlGuidShouldReturnExpectedWhenGuidIsSet()
    {
        var guid = Guid.NewGuid();
        SqlGuid expected = guid;
        _target.Guid = guid;

        Assert.Equal(expected, _target.SqlGuid);
    }

    /// <summary>
    /// Verifies that the SqlGuid property round-trips correctly.
    /// </summary>
    [Fact]
    public void SqlGuidShouldReturnExpectedWhenSqlGuidIsSet()
    {
        SqlGuid expected = Guid.NewGuid();
        _target.SqlGuid = expected;

        Assert.Equal(expected, _target.SqlGuid);
    }

    /// <summary>
    /// Verifies that the Guid property round-trips to the SqlValue property correctly.
    /// </summary>
    [Fact]
    public void SqlValueShouldReturnExpectedWhenGuidIsSet()
    {
        var guid = Guid.NewGuid();
        SqlGuid expected = guid;
        _target.Guid = guid;

        Assert.Equal(expected, _target.SqlValue);
    }

    /// <summary>
    /// Verifies that the SqlGuid property round-trips to the SqlValue property correctly.
    /// </summary>
    [Fact]
    public void SqlValueShouldReturnExpectedWhenSqlGuidIsSet()
    {
        SqlGuid expected = Guid.NewGuid();
        _target.SqlGuid = expected;

        Assert.Equal(expected, _target.SqlValue);
    }

    /// <summary>
    /// Verifies that a buffer set to null of type SqlGuid reports SqlGuid.Null through SqlValue.
    /// The null is stored without a boxed value, so SqlValue must produce SqlGuid.Null itself;
    /// returning the empty slot would hand callers of GetSqlValue a null reference.
    /// </summary>
    [Fact]
    public void SqlValue_SetToNullOfTypeSqlGuid_ReturnsSqlGuidNull()
    {
        // Arrange
        _target.SetToNullOfType(SqlBuffer.StorageType.SqlGuid);

        // Act
        object result = _target.SqlValue;

        // Assert
        Assert.Equal(SqlGuid.Null, result);
    }

    /// <summary>
    /// Verifies that a buffer assigned SqlGuid.Null reports SqlGuid.Null through SqlValue, so both
    /// ways of storing a null SqlGuid give GetSqlValue the same result.
    /// </summary>
    [Fact]
    public void SqlValue_SqlGuidNullAssigned_ReturnsSqlGuidNull()
    {
        // Arrange
        _target.SqlGuid = SqlGuid.Null;

        // Act
        object result = _target.SqlValue;

        // Assert
        Assert.Equal(SqlGuid.Null, result);
    }

    /// <summary>
    /// Verifies that a buffer set to null of type Guid or SqlGuid reports DBNull.Value through
    /// Value, the CLR null that GetValue returns for a NULL uniqueidentifier.
    /// </summary>
    [Theory]
    [InlineData(SqlBuffer.StorageType.Guid)]
    [InlineData(SqlBuffer.StorageType.SqlGuid)]
    internal void Value_SetToNullOfType_ReturnsDBNull(SqlBuffer.StorageType storageType)
    {
        // Arrange
        _target.SetToNullOfType(storageType);

        // Act
        object result = _target.Value;

        // Assert
        Assert.Same(DBNull.Value, result);
    }

    /// <summary>
    /// Verifies that a buffer assigned SqlGuid.Null reports DBNull.Value through Value, matching a
    /// buffer set to null of type SqlGuid.
    /// </summary>
    [Fact]
    public void Value_SqlGuidNullAssigned_ReturnsDBNull()
    {
        // Arrange
        _target.SqlGuid = SqlGuid.Null;

        // Act
        object result = _target.Value;

        // Assert
        Assert.Same(DBNull.Value, result);
    }

    /// <summary>
    /// Verifies that a non-null SqlGuid is reported through Value as the CLR Guid it holds, the
    /// type GetValue returns for a uniqueidentifier.
    /// </summary>
    [Fact]
    public void Value_SqlGuidAssigned_ReturnsGuid()
    {
        // Arrange
        Guid expected = Guid.NewGuid();
        _target.SqlGuid = new SqlGuid(expected);

        // Act
        object result = _target.Value;

        // Assert
        Assert.Equal(expected, result);
    }
}
