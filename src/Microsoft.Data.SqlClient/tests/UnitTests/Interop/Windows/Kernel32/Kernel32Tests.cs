// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Xunit;
using NativeKernel32 = Interop.Windows.Kernel32.Kernel32;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies managed helpers that build arguments for kernel32 calls.</summary>
public class Kernel32Tests
{
    /// <summary>
    /// Control codes must match the documented Windows CTL_CODE values, because SqlFileStream
    /// passes them to DeviceIoControl to preserve existing FILESTREAM contents.
    /// </summary>
    [Theory]
    // FSCTL_GET_REPARSE_POINT: FILE_DEVICE_FILE_SYSTEM, METHOD_BUFFERED, FILE_ANY_ACCESS.
    [InlineData((ushort)0x0009, (ushort)42, (byte)0, (byte)0, 0x000900A8u)]
    // FSCTL_GET_RETRIEVAL_POINTERS: METHOD_NEITHER.
    [InlineData((ushort)0x0009, (ushort)28, (byte)3, (byte)0, 0x00090073u)]
    // FSCTL_SET_ZERO_DATA: FILE_WRITE_DATA access.
    [InlineData((ushort)0x0009, (ushort)50, (byte)0, (byte)2, 0x000980C8u)]
    // IOCTL_DISK_GET_DRIVE_GEOMETRY: IOCTL_DISK_BASE with function zero.
    [InlineData((ushort)0x0007, (ushort)0, (byte)0, (byte)0, 0x00070000u)]
    // Largest permitted function code with every method and access bit set.
    [InlineData((ushort)0x0009, (ushort)4095, (byte)3, (byte)3, 0x0009FFFFu)]
    public void CtlCode_ValidArguments_ReturnsDocumentedControlCode(
        ushort deviceType,
        ushort function,
        byte method,
        byte access,
        uint expected)
    {
        // Act
        uint actual = NativeKernel32.CtlCode(deviceType, function, method, access);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Function codes above 4095 do not fit their 12-bit field and would corrupt the access bits,
    /// so they must be rejected instead of producing a different control code.
    /// </summary>
    [Theory]
    [InlineData((ushort)4096)]
    [InlineData(ushort.MaxValue)]
    public void CtlCode_FunctionAboveMaximum_ThrowsArgumentOutOfRange(ushort function)
    {
        // Act
        ArgumentOutOfRangeException ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => NativeKernel32.CtlCode(NativeKernel32.FILE_DEVICE_FILE_SYSTEM, function, 0, 0));

        // Assert
        Assert.Equal("function", ex.ParamName);
    }
}
