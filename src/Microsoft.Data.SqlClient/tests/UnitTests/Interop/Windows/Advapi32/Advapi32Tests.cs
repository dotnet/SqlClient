// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Security.Principal;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Microsoft.DotNet.XUnitExtensions;
using Microsoft.Win32.SafeHandles;
using Xunit;
using NativeAdvapi32 = Interop.Windows.Advapi32.Advapi32;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies token restrictions do not change the logon identity used for pooling.</summary>
public class Advapi32Tests
{
    /// <summary>
    /// A restricted token retains its source token's logon session despite reduced access.
    /// </summary>
    [Fact]
    [PlatformSpecific(TestPlatforms.Windows)]
    public void GetAuthenticationId_RestrictedToken_PreservesAuthenticationId()
    {
        // Arrange
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        using SafeAccessTokenHandle restricted = RestrictedTokenHelper.Create(identity.AccessToken);
        long expected = NativeAdvapi32.GetAuthenticationId(identity.AccessToken);

        // Act
        long actual = NativeAdvapi32.GetAuthenticationId(restricted);

        // Assert
        Assert.NotEqual(0L, expected);
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Restricting SIDs must be detected so restricted tokens cannot enter connection pools.
    /// </summary>
    [Fact]
    [PlatformSpecific(TestPlatforms.Windows)]
    public void GetIsTokenRestricted_RestrictedToken_ReturnsTrue()
    {
        // Arrange
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        using SafeAccessTokenHandle restricted = RestrictedTokenHelper.Create(identity.AccessToken);

        // Act
        bool actual = NativeAdvapi32.GetIsTokenRestricted(restricted);

        // Assert
        Assert.True(actual);
    }
}
