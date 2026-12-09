// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.InteropServices;

namespace Microsoft.Data.SqlClient;

/// <summary>
/// Native imports used to read the host process' bundle identifier on macOS.
/// </summary>
internal static partial class Interop
{
    internal static class CoreFoundation
    {
        private const string Library =
            "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        private static readonly Lazy<string?> s_mainBundleIdentifier =
            new(ResolveMainBundleIdentifier);

        /// <summary>
        /// Gets the main native process bundle's identifier, or null for an unbundled host.
        /// Called only on macOS; interop failures propagate.
        /// </summary>
        internal static string? GetMainBundleIdentifier() => s_mainBundleIdentifier.Value;

        private static string? ResolveMainBundleIdentifier()
        {
            // Both Get functions return borrowed references; neither needs CFRelease.
            IntPtr bundle = CFBundleGetMainBundle();
            if (bundle == IntPtr.Zero)
            {
                return null;
            }

            IntPtr identifier = CFBundleGetIdentifier(bundle);
            if (identifier == IntPtr.Zero)
            {
                return null;
            }

            string value = GetString(identifier);
            return value.Length == 0 ? null : value;
        }

        /// <summary>
        /// Copies a valid CFString's UTF-16 characters into a managed string.
        /// </summary>
        internal static string GetString(IntPtr value)
        {
            IntPtr length = CFStringGetLength(value);
            var characters = new char[checked((int)length.ToInt64())];
            if (characters.Length != 0)
            {
                CFStringGetCharacters(value, new CFRange { Length = length }, characters);
            }

            return new string(characters);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CFRange
        {
            internal IntPtr Location;
            internal IntPtr Length;
        }

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr CFBundleGetMainBundle();

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr CFBundleGetIdentifier(IntPtr bundle);

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr CFStringGetLength(IntPtr value);

        [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern void CFStringGetCharacters(
            IntPtr value, CFRange range,
            [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] buffer);
    }
}
