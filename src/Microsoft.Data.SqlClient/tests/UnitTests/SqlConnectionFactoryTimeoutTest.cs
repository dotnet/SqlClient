// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    public class SqlConnectionFactoryTimeoutTest
    {
        [Fact]
        public async Task OpenAsync_NonPooledLargeConnectTimeout_DoesNotThrowArgumentOutOfRangeException()
        {
            // Connect Timeout = 2_147_484 causes unchecked int multiplication (timeout * 1000) to overflow
            // to a negative value and throw ArgumentOutOfRangeException in CancellationTokenSource.CancelAfter(int).
            using var connection = new SqlConnection("Server=127.0.0.1,1;Pooling=false;Connect Timeout=2147484");
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            Exception? ex = await Record.ExceptionAsync(() => connection.OpenAsync(cts.Token));

            Assert.NotNull(ex);
            Assert.IsNotType<ArgumentOutOfRangeException>(ex);
        }
    }
}
