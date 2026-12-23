// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Text;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlTypes;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies parameter coercion and wire type selection.</summary>
[Collection(AppContextSwitchTestCollection.Name)]
public sealed class SqlParameterTests
{
    /// <summary>
    /// Verifies CP932 best fits promote only values that exceed the non-MAX byte limit.
    /// </summary>
    [Theory]
    [InlineData(7998, true, false)]
    [InlineData(7999, true, true)]
    [InlineData(7999, false, false)]
    public void GetAnsiTypeForWrite_Cp932BestFitAtByteLimit_SelectsWireType(
        int asciiLength, bool enableBestFit, bool expectedMax)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new();
        switches.UseSqlServerCodePageConversion = enableBestFit;
#if NET
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
        Encoding encoding = Encoding.GetEncoding(932);
        SqlParameter parameter = new("@value", SqlDbType.VarChar, asciiLength + 1)
        {
            Value = new string('a', asciiLength) + "\u3099"
        };
        parameter.Validate(0, isCommandProc: false);

        // Act
        MetaType type = parameter.GetAnsiTypeForWrite(parameter.InternalMetaType, encoding);

        // Assert
        Assert.Equal(expectedMax, type.IsPlp);
        Assert.Equal(asciiLength + 1, parameter.Size);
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
