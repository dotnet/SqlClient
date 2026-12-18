// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.SqlServer.Server;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies UDT attribute validation does not retain collectible types.</summary>
public class SqlUdtInfoTests
{
    /// <summary>Accepted UDT metadata must not keep its defining context alive.</summary>
    [Fact]
    public void TryGetFromType_CollectibleUdt_AllowsUnload()
    {
        // Act
        (WeakReference context, SqlUdtInfo info) = InspectCollectibleType(nameof(UserDefinedType));
        CollectContext(context);

        // Assert
        Assert.NotNull(info);
        Assert.Equal(Format.UserDefined, info.SerializationFormat);
        Assert.Equal(8, info.MaxByteSize);
        Assert.False(context.IsAlive);
    }

    /// <summary>Rejected types must not be retained by negative validation caching.</summary>
    [Fact]
    public void TryGetFromType_CollectibleNonUdt_AllowsUnload()
    {
        // Act
        (WeakReference context, SqlUdtInfo info) = InspectCollectibleType(nameof(NotUserDefinedType));
        CollectContext(context);

        // Assert
        Assert.Null(info);
        Assert.False(context.IsAlive);
    }

    /// <summary>Inspects a separate type copy and unloads outside the collecting caller's stack.</summary>
    /// <param name="typeName">The nested fixture type to inspect.</param>
    /// <returns>The context's weak reference and metadata, neither of which should root the type.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference, SqlUdtInfo) InspectCollectibleType(string typeName)
    {
        AssemblyLoadContext context = new("UdtInfoValidation", isCollectible: true);
        try
        {
            Assembly assembly = context.LoadFromAssemblyPath(typeof(SqlUdtInfoTests).Assembly.Location);
            Assert.Same(context, AssemblyLoadContext.GetLoadContext(assembly));
            Type type = assembly.GetType($"{typeof(SqlUdtInfoTests).FullName}+{typeName}", throwOnError: true)!;
            SqlUdtInfo info = SqlUdtInfo.TryGetFromType(type);
            return (new WeakReference(context), info);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>Forces finalization so a context retained by validation remains observable.</summary>
    /// <param name="context">The context whose unloading should complete.</param>
    private static void CollectContext(WeakReference context)
    {
        for (int attempt = 0; attempt < 10 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    [SqlUserDefinedType(Format.UserDefined, MaxByteSize = 8)]
    private sealed class UserDefinedType
    {
    }

    private sealed class NotUserDefinedType
    {
    }
}
#endif
