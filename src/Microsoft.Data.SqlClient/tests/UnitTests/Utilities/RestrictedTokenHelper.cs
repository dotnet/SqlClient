// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities;

/// <summary>Creates restricted Windows tokens without impersonation or administrator privileges.</summary>
internal static class RestrictedTokenHelper
{
    /// <summary>Adds a restricting World SID to a duplicate of the supplied token.</summary>
    /// <param name="source">The token to duplicate; ownership remains with the caller.</param>
    /// <returns>A restricted token owned by the caller.</returns>
    internal static SafeAccessTokenHandle Create(SafeAccessTokenHandle source)
    {
        var sid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        byte[] bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        GCHandle pinnedSid = GCHandle.Alloc(bytes, GCHandleType.Pinned);

        try
        {
            SidAndAttributes[] restrictingSids = [new() { Sid = pinnedSid.AddrOfPinnedObject() }];
            if (!CreateRestrictedToken(
                source,
                0,
                0,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                1,
                restrictingSids,
                out SafeAccessTokenHandle restricted))
            {
                int error = Marshal.GetLastWin32Error();
                restricted.Dispose();
                throw new Win32Exception(error);
            }

            return restricted;
        }
        finally
        {
            pinnedSid.Free();
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(
        SafeAccessTokenHandle existingToken,
        uint flags,
        uint disableSidCount,
        IntPtr sidsToDisable,
        uint deletePrivilegeCount,
        IntPtr privilegesToDelete,
        uint restrictedSidCount,
        [In] SidAndAttributes[] sidsToRestrict,
        out SafeAccessTokenHandle newToken);

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        internal IntPtr Sid;
        internal uint Attributes;
    }
}
