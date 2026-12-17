// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Microsoft.Data
{
    internal static class StringsHelper
    {
        public static string GetResourceString(string key) =>
            Strings.ResourceManager.GetString(key, Strings.Culture) ?? key;

        public static string Format(string format, params object[] args)
        {
            if (args is null || args.Length == 0)
            {
                return format;
            }

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is string value && value.Length > 1024)
                {
                    args[i] = value.Substring(0, 1024 - 3) + "...";
                }
            }

            return string.Format(CultureInfo.CurrentCulture, format, args);
        }
    }
}
