// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies the resource lookup and diagnostic formatting contracts of <see cref="StringsHelper"/>.
/// </summary>
public class StringsHelperTests
{
    /// <summary>
    /// Ensures a string argument at the 1,024-character limit is substituted unchanged, guarding the
    /// upper boundary of the diagnostic argument limit.
    /// </summary>
    [Fact]
    public void Format_ArgumentAtLengthLimit_ReturnsArgumentUnchanged()
    {
        // Arrange
        string value = new('x', 1024);

        // Act
        string message = StringsHelper.Format("[{0}]", value);

        // Assert
        Assert.Equal($"[{value}]", message);
    }

    /// <summary>
    /// Ensures a string argument longer than 1,024 characters is truncated to 1,021 characters plus
    /// an ellipsis, so diagnostic messages remain bounded.
    /// </summary>
    [Fact]
    public void Format_ArgumentOverLengthLimit_TruncatesWithEllipsis()
    {
        // Arrange
        string value = new('x', 1025);

        // Act
        string message = StringsHelper.Format("[{0}]", value);

        // Assert
        Assert.Equal($"[{new string('x', 1021)}...]", message);
    }

    /// <summary>
    /// Ensures numeric arguments are formatted with the current culture, which diagnostic messages
    /// shown to users rely on.
    /// </summary>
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

    /// <summary>
    /// Ensures an unknown resource key is returned as the message, preserving the lookup fallback
    /// used by localized attributes and dynamically selected resources.
    /// </summary>
    [Fact]
    public void GetResourceString_UnknownKey_ReturnsKey()
    {
        // Act
        string message = StringsHelper.GetResourceString("Unknown_Test_Resource_Key");

        // Assert
        Assert.Equal("Unknown_Test_Resource_Key", message);
    }
}
