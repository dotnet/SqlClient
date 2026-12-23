// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Microsoft.Data
{
    /// <summary>
    /// Looks up driver resource strings by key and formats resolved resource text.
    /// </summary>
    /// <remarks>
    /// Read message text directly from <see cref="Strings"/> properties when the resource is known at
    /// compile time. Use <see cref="GetResourceString"/> only when the resource key is supplied at run
    /// time, and pass resolved text to <see cref="Format"/> to substitute arguments.
    /// </remarks>
    internal static class StringsHelper
    {
        /// <summary>
        /// The maximum length of a string argument substituted by <see cref="Format"/>.
        /// </summary>
        private const int MaxArgumentLength = 1024;

        /// <summary>
        /// Gets the resource string for a key supplied at run time.
        /// </summary>
        /// <param name="key">The resource key to look up, such as a localized attribute key.</param>
        /// <returns>
        /// The resource string for <see cref="Strings.Culture"/>, falling back through the resource
        /// manager's culture chain, or <paramref name="key"/> when no resource exists for the key.
        /// </returns>
        public static string GetResourceString(string key) =>
            Strings.ResourceManager.GetString(key, Strings.Culture) ?? key;

        /// <summary>
        /// Substitutes arguments into resolved resource text using the current culture.
        /// </summary>
        /// <param name="format">
        /// The resolved composite format string, usually read from a <see cref="Strings"/> property.
        /// This is not a resource key.
        /// </param>
        /// <param name="args">The arguments to substitute; elements may be <see langword="null"/>.</param>
        /// <returns>
        /// <paramref name="format"/> unchanged when <paramref name="args"/> is <see langword="null"/>
        /// or empty; otherwise, the formatted string.
        /// </returns>
        /// <remarks>
        /// String arguments longer than 1,024 characters are truncated to their first 1,021 characters
        /// followed by <c>...</c>, which bounds diagnostic message size. Truncated values replace the
        /// corresponding elements of <paramref name="args"/>.
        /// </remarks>
        /// <exception cref="System.FormatException">
        /// <paramref name="format"/> is not a valid composite format string, or it references an
        /// argument index outside <paramref name="args"/>.
        /// </exception>
        public static string Format(string format, params object?[]? args)
        {
            if (args is null || args.Length == 0)
            {
                return format;
            }

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is string value && value.Length > MaxArgumentLength)
                {
                    args[i] = value.Substring(0, MaxArgumentLength - 3) + "...";
                }
            }

            return string.Format(CultureInfo.CurrentCulture, format, args);
        }
    }
}
