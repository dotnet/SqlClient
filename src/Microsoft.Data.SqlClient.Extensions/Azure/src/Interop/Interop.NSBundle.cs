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
    internal static partial class NSBundle
    {
        private const string LibObjcLib = "/usr/lib/libobjc.dylib";
        private const string FoundationLib =
            "/System/Library/Frameworks/Foundation.framework/Foundation";
        private const string CoreFoundationLib =
            "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        private static readonly Lazy<string?> s_mainBundleIdentifier =
            new(ResolveMainBundleIdentifier);

        /// <summary>
        /// Equivalent to the Objective-C expression <c>[[NSBundle mainBundle] bundleIdentifier]</c>.
        /// </summary>
        /// <returns>
        /// The bundle identifier of the host application (for example <c>com.contoso.myapp</c>),
        /// or <see langword="null"/> when the process is not a bundled application. Loose
        /// executables and scripts launched from a terminal have a main bundle whose
        /// <c>bundleIdentifier</c> is <c>nil</c>.
        /// </returns>
        /// <remarks>
        /// The macOS broker derives the expected redirect URI from the host application's bundle
        /// identifier, so this determines which redirect URI MSAL must be configured with. Any
        /// interop failure propagates rather than being mistaken for an unbundled host.
        /// </remarks>
        internal static string? GetMainBundleIdentifier() => s_mainBundleIdentifier.Value;

        private static string? ResolveMainBundleIdentifier()
        {
            // CFString is toll-free bridged to NSString. Calling NSClassFromString through
            // Foundation loads the framework before attempting to resolve NSBundle.
            IntPtr className = CFStringCreateWithCString(IntPtr.Zero, "NSBundle", 0x08000100);
            if (className == IntPtr.Zero)
            {
                throw new OutOfMemoryException("Could not allocate the NSBundle class name.");
            }

            try
            {
                IntPtr bundleClass = NSClassFromString(className);
                if (bundleClass == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Foundation could not resolve NSBundle.");
                }

                IntPtr pool = objc_autoreleasePoolPush();
                try
                {
                    IntPtr mainBundle = SendMessage(bundleClass, "mainBundle");
                    if (mainBundle == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("NSBundle returned no main bundle.");
                    }

                    IntPtr bundleIdentifier = SendMessage(mainBundle, "bundleIdentifier");
                    if (bundleIdentifier == IntPtr.Zero)
                    {
                        return null;
                    }

                    IntPtr utf8 = SendMessage(bundleIdentifier, "UTF8String");
                    if (utf8 == IntPtr.Zero)
                    {
                        throw new InvalidOperationException(
                            "Could not read the main bundle identifier as UTF-8.");
                    }

                    // Unix ANSI marshalling uses UTF-8; PtrToStringUTF8 is absent in netstandard2.0.
                    string? identifier = Marshal.PtrToStringAnsi(utf8);
                    return string.IsNullOrEmpty(identifier) ? null : identifier;
                }
                finally
                {
                    objc_autoreleasePoolPop(pool);
                }
            }
            finally
            {
                CFRelease(className);
            }
        }

        private static IntPtr SendMessage(IntPtr receiver, string selectorName)
        {
            IntPtr selector = sel_registerName(selectorName);

            if (selector == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"Could not register the Objective-C selector '{selectorName}'.");
            }

            return objc_msgSend(receiver, selector);
        }

        [DllImport(FoundationLib, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr NSClassFromString(IntPtr name);

        [DllImport(CoreFoundationLib, CharSet = CharSet.Ansi, ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr CFStringCreateWithCString(
            IntPtr allocator, string value, uint encoding);

        [DllImport(CoreFoundationLib, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern void CFRelease(IntPtr value);

        [DllImport(LibObjcLib, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr objc_autoreleasePoolPush();

        [DllImport(LibObjcLib, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern void objc_autoreleasePoolPop(IntPtr pool);

        [DllImport(LibObjcLib, CharSet = CharSet.Ansi, ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sel_registerName(string name);

        [DllImport(LibObjcLib, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);
    }
}
