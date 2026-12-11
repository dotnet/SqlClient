// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>
    /// Verifies driver trace IDs and safe enumeration while trace callbacks continue.
    /// </summary>
    [Trait("Set", "3")]
    public class EventSourceTest
    {
        /// <summary>
        /// Verifies that connection and command traces use the driver's declared event IDs.
        /// </summary>
        // InvalidOperationException: Collection was modified while enumerating listener event IDs.
        [Trait("category", "flaky")]
        [Trait("category", "probation")]
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void EventSourceTestAll()
        {
            // Arrange
            using DataTestUtility.MDSEventListener TraceListener = new();

            // Act
            using (SqlConnection connection = new(DataTestUtility.TCPConnectionString))
            {
                connection.Open();
                using SqlCommand command = new("SELECT @@VERSION", connection);
                using SqlDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    // Flush data
                }
            }

            // Assert
            Assert.All(TraceListener.IDs, item => { Assert.Contains(item, Enumerable.Range(1, 21)); });
        }

#nullable enable
        /// <summary>
        /// Keeps an in-progress enumeration stable when another event arrives after capture.
        /// </summary>
        [Fact]
        public void IDs_EventWrittenDuringEnumeration_PreservesSnapshot()
        {
            // Arrange
            using SnapshotEventListener listener = new();
            using EventSource source = new("Microsoft.Data.SqlClient.ListenerSnapshotTest");
            source.Write("Trace");
            IEnumerable<int> snapshot = listener.IDs;
            using IEnumerator<int> enumerator = snapshot.GetEnumerator();
            Assert.True(enumerator.MoveNext());
            int firstId = enumerator.Current;

            // Act
            // Deliver the next callback after enumeration starts, without a timing dependency.
            source.Write("Trace");
            bool hasNext = enumerator.MoveNext();

            // Assert
            Assert.False(hasNext);
            Assert.Equal(new[] { firstId }, snapshot);
            Assert.Equal(new[] { firstId, firstId }, listener.IDs);
        }

        /// <summary>
        /// Isolates snapshot assertions from unrelated driver and pool events.
        /// </summary>
        private sealed class SnapshotEventListener : DataTestUtility.BaseEventListener
        {
            /// <inheritdoc/>
            public override string Name => "Microsoft.Data.SqlClient.ListenerSnapshotTest";
        }
#nullable disable
    }
}
