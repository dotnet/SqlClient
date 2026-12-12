// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using Microsoft.Data.SqlTypes;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies parameter type inference and value coercion.</summary>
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
    /// Supplies the string parameter types that a character array can be sent as.
    /// </summary>
    public static TheoryData<SqlDbType> StringParameterTypes => new()
    {
        SqlDbType.Char, SqlDbType.VarChar, SqlDbType.Text,
        SqlDbType.NChar, SqlDbType.NVarChar, SqlDbType.NText
    };

    /// <summary>
    /// Reading the inferred <see cref="SqlParameter.DbType"/> keeps the caller's character array as
    /// the value.
    /// </summary>
    [Fact]
    public void DbType_CharArrayValue_InfersStringAndKeepsArray()
    {
        // Arrange
        char[] value = "abcdefgh".ToCharArray();
        SqlParameter parameter = new() { Value = value, Size = 2 };

        // Act
        DbType dbType = parameter.DbType;

        // Assert
        Assert.Equal(DbType.String, dbType);
        Assert.Same(value, parameter.Value);
    }

    /// <summary>
    /// Reading the inferred <see cref="SqlParameter.SqlDbType"/> keeps the caller's character array
    /// as the value.
    /// </summary>
    [Fact]
    public void SqlDbType_CharArrayValue_InfersNVarCharAndKeepsArray()
    {
        // Arrange
        char[] value = "abcdefgh".ToCharArray();
        SqlParameter parameter = new() { Value = value, Size = 2 };

        // Act
        SqlDbType sqlDbType = parameter.SqlDbType;

        // Assert
        Assert.Equal(SqlDbType.NVarChar, sqlDbType);
        Assert.Same(value, parameter.Value);
    }

    /// <summary>
    /// Validating a parameter with an inferred type keeps the caller's character array as the
    /// value.
    /// </summary>
    [Fact]
    public void Validate_CharArrayValueWithInferredType_KeepsArray()
    {
        // Arrange
        char[] value = "abcdefgh".ToCharArray();
        SqlParameter parameter = new() { Value = value, Size = 2 };

        // Act
        parameter.Validate(0, isCommandProc: false);

        // Assert
        Assert.Same(value, parameter.Value);
    }

    /// <summary>
    /// Coercion with an inferred type copies only the characters that
    /// <see cref="SqlParameter.Size"/> allows.
    /// </summary>
    [Fact]
    public void GetCoercedValue_CharArrayWithSizeAndInferredType_ReturnsLeadingCharacters()
    {
        // Arrange
        SqlParameter parameter = new() { Value = "abcdefgh".ToCharArray(), Size = 2 };
        parameter.Validate(0, isCommandProc: false);

        // Act
        object coercedValue = parameter.GetCoercedValue();

        // Assert
        Assert.Equal("ab", coercedValue);
    }

    /// <summary>
    /// Coercion with an explicit string type copies only the characters that
    /// <see cref="SqlParameter.Size"/> allows.
    /// </summary>
    /// <param name="sqlDbType">The explicit parameter type.</param>
    [Theory]
    [MemberData(nameof(StringParameterTypes))]
    public void GetCoercedValue_CharArrayWithSizeAndExplicitType_ReturnsLeadingCharacters(
        SqlDbType sqlDbType)
    {
        // Arrange
        SqlParameter parameter = new()
        {
            SqlDbType = sqlDbType,
            Value = "abcdefgh".ToCharArray(),
            Size = 2
        };
        parameter.Validate(0, isCommandProc: false);

        // Act
        object coercedValue = parameter.GetCoercedValue();

        // Assert
        Assert.Equal("ab", coercedValue);
    }

    /// <summary>
    /// Coercion keeps the characters before <see cref="SqlParameter.Offset"/>, because the offset
    /// is applied when the value is written.
    /// </summary>
    [Fact]
    public void GetCoercedValue_CharArrayWithSizeAndOffset_ReturnsCharactersUpToOffsetPlusSize()
    {
        // Arrange
        SqlParameter parameter = new() { Value = "abcdefgh".ToCharArray(), Offset = 3, Size = 2 };
        parameter.Validate(0, isCommandProc: false);

        // Act
        object coercedValue = parameter.GetCoercedValue();

        // Assert
        Assert.Equal("abcde", coercedValue);
    }

    /// <summary>
    /// A size that is not set (0) or is the maximum (-1) does not limit the coerced value.
    /// </summary>
    /// <param name="size">The parameter size.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void GetCoercedValue_CharArrayWithUnlimitedSize_ReturnsAllCharacters(int size)
    {
        // Arrange
        SqlParameter parameter = new()
        {
            SqlDbType = SqlDbType.NVarChar,
            Value = "abcdefgh".ToCharArray(),
            Size = size
        };
        parameter.Validate(0, isCommandProc: false);

        // Act
        object coercedValue = parameter.GetCoercedValue();

        // Assert
        Assert.Equal("abcdefgh", coercedValue);
    }

    /// <summary>
    /// A size and offset that reach or pass the end of the array, including sums above
    /// <see cref="int.MaxValue"/>, do not limit the coerced value.
    /// </summary>
    /// <param name="offset">The parameter offset.</param>
    /// <param name="size">The parameter size.</param>
    [Theory]
    [InlineData(0, 8)]
    [InlineData(0, 9)]
    [InlineData(6, 2)]
    [InlineData(8, 1)]
    [InlineData(9, 1)]
    [InlineData(1, int.MaxValue)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void GetCoercedValue_CharArrayWithSizeAndOffsetPastEnd_ReturnsAllCharacters(
        int offset,
        int size)
    {
        // Arrange
        SqlParameter parameter = new()
        {
            Value = "abcdefgh".ToCharArray(),
            Offset = offset,
            Size = size
        };
        parameter.Validate(0, isCommandProc: false);

        // Act
        object coercedValue = parameter.GetCoercedValue();

        // Assert
        Assert.Equal("abcdefgh", coercedValue);
    }

    /// <summary>
    /// Changing <see cref="SqlParameter.Size"/> after a coercion replaces the cached coerced value.
    /// </summary>
    /// <param name="newSize">The size set after the first coercion.</param>
    /// <param name="expected">The coerced value expected for the new size.</param>
    [Theory]
    [InlineData(4, "abcd")]
    [InlineData(1, "a")]
    [InlineData(0, "abcdefgh")]
    [InlineData(-1, "abcdefgh")]
    public void GetCoercedValue_CharArrayAfterSizeChange_ReturnsCharactersForNewSize(
        int newSize,
        string expected)
    {
        // Arrange
        SqlParameter parameter = new() { Value = "abcdefgh".ToCharArray(), Size = 2 };
        // The first coercion caches a value that holds only two characters.
        parameter.Validate(0, isCommandProc: false);
        Assert.Equal("ab", parameter.GetCoercedValue());

        // Act
        parameter.Size = newSize;
        parameter.Validate(0, isCommandProc: false);
        object coercedValue = parameter.GetCoercedValue();

        // Assert
        Assert.Equal(expected, coercedValue);
    }

    /// <summary>
    /// Changing <see cref="SqlParameter.Offset"/> after a coercion replaces the cached coerced
    /// value.
    /// </summary>
    [Fact]
    public void GetCoercedValue_CharArrayAfterOffsetChange_ReturnsCharactersForNewOffset()
    {
        // Arrange
        SqlParameter parameter = new() { Value = "abcdefgh".ToCharArray(), Size = 2 };
        // The first coercion caches a value that holds only two characters.
        parameter.Validate(0, isCommandProc: false);
        Assert.Equal("ab", parameter.GetCoercedValue());

        // Act
        parameter.Offset = 3;
        parameter.Validate(0, isCommandProc: false);
        object coercedValue = parameter.GetCoercedValue();

        // Assert
        Assert.Equal("abcde", coercedValue);
    }

    /// <summary>
    /// Changing <see cref="SqlParameter.Size"/> after the actual size was calculated replaces the
    /// cached actual size.
    /// </summary>
    [Fact]
    public void GetActualSize_CharArrayAfterSizeChange_ReturnsBytesForNewSize()
    {
        // Arrange
        SqlParameter parameter = new()
        {
            SqlDbType = SqlDbType.NVarChar,
            Value = "abcdefgh".ToCharArray(),
            Size = 2
        };
        // The first calculation caches the size of two UTF-16 characters.
        parameter.Validate(0, isCommandProc: false);
        Assert.Equal(4, parameter.GetActualSize());

        // Act
        parameter.Size = 4;
        parameter.Validate(0, isCommandProc: false);
        int actualSize = parameter.GetActualSize();

        // Assert
        Assert.Equal(8, actualSize);
    }
}
