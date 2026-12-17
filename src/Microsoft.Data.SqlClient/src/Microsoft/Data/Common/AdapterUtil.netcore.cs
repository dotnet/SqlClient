// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using IsolationLevel = System.Data.IsolationLevel;

namespace Microsoft.Data.Common
{
    internal static partial class ADP
    {
        // ConnectionUtil
        internal static Exception IncorrectPhysicalConnectionType() =>
            new ArgumentException(Strings.SNI_IncorrectPhysicalConnectionType);
    }
}

#endif
