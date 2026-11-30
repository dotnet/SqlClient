// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Data.SqlClient.Tests.Common;
#if NET
using System.Runtime.InteropServices;
using SwitchValue = Microsoft.Data.SqlClient.LocalAppContextSwitches.SwitchValue;
#endif
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Provides unit tests for verifying the default values of all SqlClient-specific AppContext switches.
/// </summary>
[Collection(AppContextSwitchTestCollection.Name)]
public class LocalAppContextSwitchesTest
{
    /// <summary>Verifies automatic discovery is cached separately from an unread switch.</summary>
    [Fact]
    public void UseBulkCopyCatalogMetadataDiscovery_Unset_CachesAutomaticMode()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new();
        switches.UseBulkCopyCatalogMetadataDiscovery = null;

        // Act
        bool? mode = LocalAppContextSwitches.UseBulkCopyCatalogMetadataDiscovery;

        // Assert
        Assert.Null(mode);
        Assert.Equal(LocalAppContextSwitches.SwitchValue.Automatic,
            LocalAppContextSwitches.s_useBulkCopyCatalogMetadataDiscovery);
        Assert.Null(LocalAppContextSwitches.UseBulkCopyCatalogMetadataDiscovery);
    }

    /// <summary>
    /// Tests the default values of every AppContext switch used by SqlClient.
    /// </summary>
    [Fact]
    public void TestDefaultAppContextSwitchValues()
    {
        // Arrange
        // LocalAppContextSwitches caches each switch value on first access for
        // the lifetime of the process.  Other tests running in parallel may
        // already have triggered caching, or may use LocalAppContextSwitchesHelper
        // to mutate the cached values.  To make this test
        // deterministic, acquire the helper (which serializes against every
        // other helper user via a process-wide semaphore) and reset each
        // cached field to None so the properties re-read from AppContext.
        using LocalAppContextSwitchesHelper switchesHelper = new();

        switchesHelper.EnableMultiSubnetFailoverByDefault = null;
        switchesHelper.IgnoreServerProvidedFailoverPartner = null;
        switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors = null;
        switchesHelper.EnableTransactionIsolationLevelReset = null;
        switchesHelper.LegacyRowVersionNullBehavior = null;
        switchesHelper.LegacyVarTimeZeroScaleBehaviour = null;
        switchesHelper.MakeReadAsyncBlocking = null;
        switchesHelper.SuppressInsecureTlsWarning = null;
        switchesHelper.TruncateScaledDecimal = null;
        switchesHelper.UseSqlServerCodePageConversion = null;
        switchesHelper.UseCompatibilityAsyncBehaviour = null;
        switchesHelper.UseCompatibilityProcessSni = null;
        switchesHelper.UseConnectionPoolV2 = null;
        switchesHelper.UseOverallConnectTimeoutForPoolWait = null;
        switchesHelper.UseLegacyIdleTimeoutBehavior = null;
        switchesHelper.UseBulkCopyCatalogMetadataDiscovery = null;
        switchesHelper.UseMinimumLoginTimeout = null;
        #if NET
        switchesHelper.EnableAppConfig = null;
        switchesHelper.GlobalizationInvariantMode = null;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            switchesHelper.UseManagedNetworking = null;
        }
        #endif
        #if NETFRAMEWORK
        switchesHelper.DisableTnirByDefault = null;
        #endif

        // Act
        bool overallConnectTimeout = switchesHelper.UseOverallConnectTimeoutForPoolWait == true;

        // Assert
        Assert.False(switchesHelper.LegacyRowVersionNullBehavior);
        Assert.False(switchesHelper.SuppressInsecureTlsWarning);
        Assert.False(switchesHelper.MakeReadAsyncBlocking);
        Assert.True(switchesHelper.UseMinimumLoginTimeout);
        Assert.True(switchesHelper.LegacyVarTimeZeroScaleBehaviour);
        Assert.True(switchesHelper.UseCompatibilityProcessSni);
        Assert.True(switchesHelper.UseCompatibilityAsyncBehaviour);
        Assert.True(switchesHelper.UseLegacyIdleTimeoutBehavior);
        Assert.Null(switchesHelper.UseBulkCopyCatalogMetadataDiscovery);
        Assert.False(switchesHelper.UseConnectionPoolV2);
        Assert.True(overallConnectTimeout);
        Assert.False(switchesHelper.TruncateScaledDecimal);
        Assert.False(switchesHelper.UseSqlServerCodePageConversion);
        Assert.False(switchesHelper.IgnoreServerProvidedFailoverPartner);
        Assert.False(switchesHelper.UseLegacyFailoverAlternationOnLoginSqlErrors);
        Assert.False(switchesHelper.EnableTransactionIsolationLevelReset);
        Assert.True(switchesHelper.EnableMultiSubnetFailoverByDefault);
        #if NET
        Assert.True(switchesHelper.EnableAppConfig);
        Assert.False(switchesHelper.GlobalizationInvariantMode);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.False(switchesHelper.UseManagedNetworking);
        }
        else
        {
            // On .NET Unix, native SNI is unavailable, so UseManagedNetworking
            // is a constant true.
            Assert.True(switchesHelper.UseManagedNetworking);
        }
        #endif
        #if NETFRAMEWORK
        Assert.True(switchesHelper.DisableTnirByDefault);
        #endif
    }

    /// <summary>
    /// Unset compatibility switches report their default configured values.
    /// </summary>
    [Fact]
    public void DriverProperties_Report_Default_Compatibility()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switchesHelper = new();
        switchesHelper.UseConnectionPoolV2 = null;
        switchesHelper.UseCompatibilityAsyncBehaviour = null;
        switchesHelper.UseCompatibilityProcessSni = null;

        // Act
        bool configuredAsync = LocalAppContextSwitches.UseCompatibilityAsyncBehaviourConfigured;
        SqlClientDriverProperties properties = SqlClientDriverPropertiesResolver.Current;

        // Assert
        Assert.True(configuredAsync);
        Assert.Equal((SqlClientDriverProperties)6, properties);
    }

    /// <summary>
    /// Telemetry reports configured switch values independently, even when
    /// ProcessSni compatibility forces the effective async behavior to true.
    /// </summary>
    [Theory]
    [InlineData(false, false, false, 0)]
    [InlineData(true, false, false, 1)]
    [InlineData(false, true, false, 2)]
    [InlineData(true, true, false, 3)]
    [InlineData(false, false, true, 4)]
    [InlineData(true, false, true, 5)]
    [InlineData(false, true, true, 6)]
    [InlineData(true, true, true, 7)]
    public void DriverProperties_Report_Configured_Compatibility(
        bool useConnectionPoolV2,
        bool useCompatibilityAsyncBehaviour,
        bool useCompatibilityProcessSni,
        int expected)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switchesHelper = new();
        switchesHelper.UseConnectionPoolV2 = useConnectionPoolV2;
        switchesHelper.UseCompatibilityAsyncBehaviour = useCompatibilityAsyncBehaviour;
        switchesHelper.UseCompatibilityProcessSni = useCompatibilityProcessSni;
        bool expectedEffectiveAsync = useCompatibilityAsyncBehaviour || useCompatibilityProcessSni;

        // Act
        bool configuredAsync = LocalAppContextSwitches.UseCompatibilityAsyncBehaviourConfigured;
        bool effectiveAsync = LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
        SqlClientDriverProperties properties = SqlClientDriverPropertiesResolver.Current;

        // Assert
        Assert.Equal(useCompatibilityAsyncBehaviour, configuredAsync);
        Assert.Equal(expectedEffectiveAsync, effectiveAsync);
        Assert.Equal((SqlClientDriverProperties)expected, properties);
    }

    #if NET
    /// <summary>
    /// Verifies the managed-networking setter mutates its cache only on Windows and restores it
    /// when the helper is disposed.
    /// </summary>
    [Fact]
    public void UseManagedNetworkingSetter_MutatesOnlyOnWindowsAndRestoresOriginalValue()
    {
        SwitchValue original = LocalAppContextSwitches.s_useManagedNetworking;
        bool newValue = original != SwitchValue.True;
        SwitchValue expected = newValue ? SwitchValue.True : SwitchValue.False;

        try
        {
            using (LocalAppContextSwitchesHelper switchesHelper = new())
            {
                switchesHelper.UseManagedNetworking = newValue;

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    Assert.Equal(expected, LocalAppContextSwitches.s_useManagedNetworking);
                }
                else
                {
                    Assert.Equal(original, LocalAppContextSwitches.s_useManagedNetworking);
                }
            }

            Assert.Equal(original, LocalAppContextSwitches.s_useManagedNetworking);
        }
        finally
        {
            LocalAppContextSwitches.s_useManagedNetworking = original;
        }
    }
    #endif
}
