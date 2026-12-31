// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NETFRAMEWORK

using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Interop.Windows.Sni;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies that .NET Framework processes on architectures without a native SNI build fail
/// every SNI call with a clear platform error instead of invoking a missing native library.
/// </summary>
public class SniNativeMethodsNotSupportedTests
{
    /// <summary>
    /// Gets the signature of every SNI entry point, so new interface members are covered too.
    /// </summary>
    public static TheoryData<string> SniMethodSignatures
    {
        get
        {
            TheoryData<string> data = new();
            foreach (MethodInfo method in typeof(ISniNativeMethods).GetMethods())
            {
                data.Add(method.ToString());
            }

            return data;
        }
    }

    /// <summary>
    /// Every SNI entry point throws <see cref="PlatformNotSupportedException"/> naming the
    /// unsupported process architecture, regardless of the arguments supplied.
    /// </summary>
    [Theory]
    [MemberData(nameof(SniMethodSignatures))]
    public void SniMethod_UnsupportedArchitecture_ThrowsPlatformNotSupported(string signature)
    {
        // Arrange
        ISniNativeMethods methods = new SniNativeMethodsNotSupported(Architecture.Arm);
        MethodInfo method = typeof(ISniNativeMethods).GetMethods()
            .Single(m => m.ToString() == signature);
        object[] arguments = new object[method.GetParameters().Length];

        // Act
        TargetInvocationException ex = Assert.Throws<TargetInvocationException>(
            () => method.Invoke(methods, arguments));

        // Assert
        PlatformNotSupportedException inner =
            Assert.IsType<PlatformNotSupportedException>(ex.InnerException);
        Assert.Contains("'Arm'", inner.Message);
    }
}

#endif
