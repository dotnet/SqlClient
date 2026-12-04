// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.SqlTypes;
using System.Reflection;
using System.Text;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies ANSI declaration sizing and preparation response handling in SqlCommand.</summary>
public class SqlCommandTests
{
    /// <summary>
    /// Uses UTF-8 bytes to select bounded or MAX declarations while preserving character-based Size.
    /// </summary>
    [Theory]
    [InlineData("\u00e9", 4000, 8000, false)]
    [InlineData("\u00e9", 4001, 8000, true)]
    [InlineData("\u00e9", 4001, 0, true)]
    [InlineData("\u20ac", 2666, 8000, false)]
    [InlineData("\u20ac", 2667, 8000, true)]
    [InlineData("\U0001f600", 2001, 8000, true)]
    [InlineData("a", 8000, 8000, false)]
    [InlineData("\u00e9", 4001, 4000, false)]
    [InlineData("\u00e9", 4001, -1, true)]
    public void BuildParamList_Utf8Value_UsesEncodedByteCount(
        string character, int count, int size, bool expectMax)
    {
        // Arrange
        string text = string.Concat(System.Linq.Enumerable.Repeat(character, count));
        SqlParameter parameter = new("@p", SqlDbType.VarChar, size) { Value = text };
        int expectedCharacters = size > 0 ? Math.Min(size, text.Length) : text.Length;
        int expectedBytes = Encoding.UTF8.GetByteCount(text.Substring(0, expectedCharacters));
        string expectedDeclaration = expectMax ? "@p varchar(max)" :
            $"@p varchar({Math.Max(size, expectedBytes)})";

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains(expectedDeclaration, declaration);
        Assert.Equal(expectMax, parameter.InternalMetaType.IsPlp);
        Assert.Equal(expectedCharacters, parameter.GetActualSize());
    }

    /// <summary>SqlString values exceeding the UTF-8 byte limit also require MAX declarations.</summary>
    [Fact]
    public void BuildParamList_SqlStringUtf8Value_PromotesToMax()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 8000)
        {
            Value = new SqlString(new string('\u00e9', 4001))
        };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains("@p varchar(max)", declaration);
        Assert.True(parameter.InternalMetaType.IsPlp);
        Assert.Equal(4001, parameter.GetActualSize());
    }

    /// <summary>Uses the negotiated single-byte encoding instead of assuming every ANSI value is UTF-8.</summary>
    [Fact]
    public void BuildParamList_SingleByteEncoding_DoesNotPromote()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 8000)
        {
            Value = new string('\u00e9', 4001)
        };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.GetEncoding(28591));

        // Assert
        Assert.Contains("@p varchar(8000)", declaration);
        Assert.False(parameter.InternalMetaType.IsPlp);
    }

    /// <summary>Counts only the transmitted slice when an offset skips a single-byte prefix.</summary>
    [Fact]
    public void BuildParamList_Offset_UsesTransmittedSlice()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 4001)
        {
            Value = new string('a', 4001) + new string('\u00e9', 4001),
            Offset = 4001
        };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains("@p varchar(max)", declaration);
    }

    /// <summary>Combines offsets and explicit truncation before selecting the declaration's byte capacity.</summary>
    [Theory]
    [InlineData(4000, 0, false)]
    [InlineData(4001, 0, true)]
    [InlineData(4000, 8000, false)]
    [InlineData(4001, 8000, true)]
    [InlineData(4001, 4000, false)]
    public void BuildParamList_OffsetNearEnd_UsesRemainingCharacters(
        int count, int size, bool expectMax)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, size)
        {
            Value = "a" + new string('\u00e9', count),
            Offset = 1
        };
        int expectedCharacters = size > 0 ? Math.Min(size, count) : count;
        string expectedDeclaration = expectMax ? "@p varchar(max)" :
            $"@p varchar({Math.Max(size, expectedCharacters * 2)})";

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Equal(expectMax, parameter.InternalMetaType.IsPlp);
        Assert.Equal(expectedCharacters, parameter.GetActualSize());
        Assert.Contains(expectedDeclaration, declaration);
    }

    /// <summary>Changing Offset invalidates the cached payload length before the next declaration is built.</summary>
    [Fact]
    public void BuildParamList_OffsetChanged_RecalculatesTransmittedLength()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar)
        {
            Value = new string('\u00e9', 4000)
        };
        BuildDeclaration(parameter, Encoding.UTF8);
        int initialLength = parameter.GetActualSize();

        // Act
        parameter.Offset = 1;
        int lengthAfterOffset = parameter.GetActualSize();
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Equal(4000, initialLength);
        Assert.Equal(3999, lengthAfterOffset);
        Assert.Equal(3999, parameter.GetActualSize());
        Assert.Contains("@p varchar(7998)", declaration);
    }

    /// <summary>Supplies CLR and SQL nulls without requiring string conversion for byte sizing.</summary>
    public static TheoryData<object> NullAnsiValues => new()
    {
        DBNull.Value,
        SqlString.Null
    };

    /// <summary>Null input values keep their bounded declaration without string conversion.</summary>
    [Theory]
    [MemberData(nameof(NullAnsiValues))]
    public void BuildParamList_NullValue_DoesNotPromote(object value)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 8000) { Value = value };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains("@p varchar(8000)", declaration);
        Assert.False(parameter.InternalMetaType.IsPlp);
    }

    /// <summary>A returned handle commits the capacities belonging to that preparation.</summary>
    [Fact]
    public void OnReturnValue_PrepareHandle_CommitsPreparedCapacity()
    {
        // Arrange
        using SqlCommand command = new();
        int[] pendingCapacities = { 8000 };
        typeof(SqlCommand).GetField("_pendingParameterByteCapacities",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, pendingCapacities);
        typeof(SqlCommand).GetField("_inPrepare",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, true);
        TdsReturnValueToken token = new();
        token.Value.Int32 = 123;

        // Act
        command.OnReturnValue(token, null!);

        // Assert
        Assert.False(command.InPrepare);
        Assert.Same(pendingCapacities, typeof(SqlCommand).GetField(
            "_preparedParameterByteCapacities", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(command));
        Assert.Equal(123, typeof(SqlCommand).GetField("_prepareHandle",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(command));
    }

    /// <summary>
    /// A null handle leaves no committed preparation capacity after a failed prepare.
    /// </summary>
    [Fact]
    public void OnReturnValue_NullPrepareHandle_DoesNotCommitPreparedCapacity()
    {
        // Arrange
        using SqlCommand command = new();
        typeof(SqlCommand).GetField("_pendingParameterByteCapacities",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, new[] { 8000 });
        typeof(SqlCommand).GetField("_inPrepare",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, true);
        TdsReturnValueToken token = new();
        token.Value.SetToNullOfType(SqlBuffer.StorageType.Int32);

        // Act
        command.OnReturnValue(token, null!);

        // Assert
        Assert.False(command.InPrepare);
        Assert.Null(typeof(SqlCommand).GetField("_preparedParameterByteCapacities",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(command));
    }

    /// <summary>
    /// Builds a declaration using a parser with the negotiated encoding and releases parameter ownership afterward.
    /// </summary>
    /// <param name="parameter">The parameter to validate and declare.</param>
    /// <param name="encoding">The encoding negotiated by the connection.</param>
    /// <returns>The SQL declaration emitted for the parameter.</returns>
    private static string BuildDeclaration(SqlParameter parameter, Encoding encoding)
    {
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(parser, encoding);
        using SqlCommand command = new();
        command.Parameters.Add(parameter);
        try
        {
            MethodInfo buildParamList = typeof(SqlCommand).GetMethod(
                "BuildParamList", BindingFlags.Instance | BindingFlags.NonPublic)!;
            string declaration = (string)buildParamList.Invoke(
                command, new object[] { parser, command.Parameters, false })!;

            return declaration;
        }
        finally
        {
            // Disposing a command does not release its parameters for the next declaration.
            command.Parameters.Clear();
        }
    }
}
