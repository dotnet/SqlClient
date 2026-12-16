// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Reflection;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.Reliability
{
    public class SqlRetryIntervalEnumeratorTest
    {
        [Fact]
        public void Clone_DoesNotShareNonThreadSafeRandomInstanceAcrossClones()
        {
            SqlRetryIntervalBaseEnumerator[] enumerators =
            [
                new SqlExponentialIntervalEnumerator(TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5)),
                new SqlIncrementalIntervalEnumerator(TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5)),
                new SqlFixedIntervalEnumerator(TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5)),
            ];

            foreach (SqlRetryIntervalBaseEnumerator original in enumerators)
            {
                object clone = original.Clone();
                FieldInfo? randomField = original.GetType().GetField("random", BindingFlags.Instance | BindingFlags.NonPublic);
                if (randomField is not null)
                {
                    object? r1 = randomField.GetValue(original);
                    object? r2 = randomField.GetValue(clone);
                    Assert.False(ReferenceEquals(r1, r2), $"{original.GetType().Name}.Clone() shared the same Random instance.");
                }

                // Verify cloned enumerator produces valid intervals.
                var typedClone = (SqlRetryIntervalBaseEnumerator)clone;
                Assert.True(typedClone.MoveNext());
                Assert.True(typedClone.Current > TimeSpan.Zero);
            }
        }
    }
}
