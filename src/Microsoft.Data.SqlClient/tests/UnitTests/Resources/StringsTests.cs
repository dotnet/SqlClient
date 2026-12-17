// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Resources;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies that the generated accessors can read the driver's embedded resources.</summary>
public class StringsTests
{
    /// <summary>
    /// Ensures each neutral resource has a same-named accessor and that the accessor returns its value.
    /// </summary>
    [Fact]
    public void GetValue_NeutralCulture_MatchesResourceKeysAndValues()
    {
        // Arrange
        CultureInfo originalUICulture = CultureInfo.CurrentUICulture;
        try
        {
            // Select the neutral strings without changing the process-wide resource culture override.
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            ResourceSet? resources = Strings.ResourceManager.GetResourceSet(
                CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);

            // Act
            // Invoke every string accessor to catch incorrect lookups as well as missing accessor names.
            var actual = typeof(Strings)
                .GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(property => property.PropertyType == typeof(string))
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .Select(property => (property.Name, Value: (string?)property.GetValue(null)))
                .ToArray();

            // Assert
            Assert.NotNull(resources);
            var expected = resources.Cast<DictionaryEntry>()
                .Select(entry => (Name: (string)entry.Key, Value: (string?)entry.Value))
                .OrderBy(entry => entry.Name, StringComparer.Ordinal);
            Assert.Equal(expected, actual);
        }
        finally
        {
            // Cleanup
            CultureInfo.CurrentUICulture = originalUICulture;
        }
    }
}
