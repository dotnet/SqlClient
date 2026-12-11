// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.InteropServices;
using Microsoft.Data.SqlClient.Tests.Common;

namespace Microsoft.Data.SqlClient.Extensions.Azure.Test;

/// <summary>
/// Verifies native CFString conversion without depending on the test host's bundle identity.
/// </summary>
public class CoreFoundationTests
{
    private const string Library =
        "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    /// <summary>
    /// Native UTF-16 content, including empty strings and surrogate pairs, is preserved.
    /// </summary>
    [ConditionalTheory(typeof(Config), nameof(Config.OnMacOS))]
    [InlineData("")]
    [InlineData("com.contoso.sqlclient")]
    [InlineData("com.contoso.\u00e9\ud83d\ude00")]
    public void GetString_NativeString_PreservesCharacters(string expected)
    {
        // Arrange
        char[] characters = expected.ToCharArray();
        IntPtr value = CFStringCreateWithCharacters(
            IntPtr.Zero, characters, new IntPtr(characters.Length));
        Assert.NotEqual(IntPtr.Zero, value);

        try
        {
            // Act
            string actual = Interop.macOS.CoreFoundation.GetString(value);

            // Assert
            Assert.Equal(expected, actual);
        }
        finally
        {
            // Cleanup
            CFRelease(value);
        }
    }

    /// <summary>
    /// The conversion allocates from the native length rather than truncating to a fixed buffer.
    /// </summary>
    [ConditionalFact(typeof(Config), nameof(Config.OnMacOS))]
    public void GetString_LongNativeString_ReturnsEntireString()
    {
        // Arrange
        string expected = new('a', 1024);
        IntPtr value = CFStringCreateWithCharacters(
            IntPtr.Zero, expected.ToCharArray(), new IntPtr(expected.Length));
        Assert.NotEqual(IntPtr.Zero, value);

        try
        {
            // Act
            string actual = Interop.macOS.CoreFoundation.GetString(value);

            // Assert
            Assert.Equal(expected, actual);
        }
        finally
        {
            // Cleanup
            CFRelease(value);
        }
    }

    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr CFStringCreateWithCharacters(
        IntPtr allocator,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] characters,
        IntPtr length);

    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern void CFRelease(IntPtr value);
}
