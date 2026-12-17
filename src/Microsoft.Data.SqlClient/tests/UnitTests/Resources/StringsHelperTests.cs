// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

public class StringsHelperTests
{
    [Theory]
    [InlineData(1024)]
    [InlineData(1025)]
    public void Format_LongArgument_PreservesLengthLimit(int length)
    {
        // Arrange
        string value = new('x', length);
        string expected = length == 1024 ? value : new string('x', 1021) + "...";

        // Act
        string message = StringsHelper.Format("[{0}]", value);

        // Assert
        Assert.Equal($"[{expected}]", message);
    }

    [Fact]
    public void Format_NumberArgument_UsesCurrentCulture()
    {
        // Arrange
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = ",";
        try
        {
            CultureInfo.CurrentCulture = culture;

            // Act
            string message = StringsHelper.Format("[{0:F1}]", 1.5);

            // Assert
            Assert.Equal("[1,5]", message);
        }
        finally
        {
            // Cleanup
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void GetResourceString_UnknownKey_ReturnsKey()
    {
        // Act
        string message = StringsHelper.GetResourceString("Unknown_Test_Resource_Key");

        // Assert
        Assert.Equal("Unknown_Test_Resource_Key", message);
    }
}
