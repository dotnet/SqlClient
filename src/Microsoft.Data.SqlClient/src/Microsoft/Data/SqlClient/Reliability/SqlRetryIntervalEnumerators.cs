// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

namespace Microsoft.Data.SqlClient
{
    internal class SqlExponentialIntervalEnumerator : SqlRetryIntervalBaseEnumerator
    {
        private int internalCounter = 1;
        private readonly int maxRandom;
        private readonly int minRandom;
#if !NET
        private Random random = new Random(Guid.NewGuid().GetHashCode());
#endif

        public SqlExponentialIntervalEnumerator(TimeSpan deltaBackoffTime, TimeSpan maxTimeInterval, TimeSpan minTimeInterval)
            : base(deltaBackoffTime, maxTimeInterval, minTimeInterval)
        {
            var tempMax = GapTimeInterval.TotalMilliseconds * 1.2;
            var tempMin = GapTimeInterval.TotalMilliseconds * 0.8;
            maxRandom = tempMax < int.MaxValue ? Convert.ToInt32(tempMax) : int.MaxValue;
            minRandom = tempMin < int.MaxValue ? Convert.ToInt32(tempMin) : Convert.ToInt32(int.MaxValue * 0.6);
        }

        protected override TimeSpan GetNextInterval()
        {
#if NET
            Random rng = Random.Shared;
#else
            Random rng = random;
#endif
            var delta = (Math.Pow(2.0, internalCounter++) - 1.0) * rng.Next(minRandom, maxRandom);
            var newTimeMilliseconds = MinTimeInterval.TotalMilliseconds + delta;
            newTimeMilliseconds = newTimeMilliseconds < MaxTimeInterval.TotalMilliseconds ? newTimeMilliseconds
                : rng.NextDouble() * (MaxTimeInterval.TotalMilliseconds * 0.2) + (MaxTimeInterval.TotalMilliseconds * 0.8);
            var newValue = TimeSpan.FromMilliseconds(newTimeMilliseconds);

            Current = newValue < MinTimeInterval ? MinTimeInterval : newValue;
            return Current;
        }

        public override void Reset()
        {
            base.Reset();
            internalCounter = 1;
        }

        public override object Clone()
        {
            var clone = (SqlExponentialIntervalEnumerator)MemberwiseClone();
#if !NET
            clone.random = new Random(Guid.NewGuid().GetHashCode());
#endif
            return clone;
        }
    }

    internal class SqlIncrementalIntervalEnumerator : SqlRetryIntervalBaseEnumerator
    {
        private readonly int maxRandom;
        private readonly int minRandom;
#if !NET
        private Random random = new Random(Guid.NewGuid().GetHashCode());
#endif

        public SqlIncrementalIntervalEnumerator(TimeSpan timeInterval, TimeSpan maxTimeInterval, TimeSpan minTimeInterval)
            : base(timeInterval, maxTimeInterval, minTimeInterval)
        {
            var tempMax = GapTimeInterval.TotalMilliseconds * 1.2;
            var tempMin = GapTimeInterval.TotalMilliseconds * 0.8;
            maxRandom = tempMax < int.MaxValue ? Convert.ToInt32(tempMax) : int.MaxValue;
            minRandom = tempMin < int.MaxValue ? Convert.ToInt32(tempMin) : Convert.ToInt32(int.MaxValue * 0.6);
        }

        protected override TimeSpan GetNextInterval()
        {
#if NET
            Random rng = Random.Shared;
#else
            Random rng = random;
#endif
            var newTimeMilliseconds = Current.TotalMilliseconds + rng.Next(minRandom, maxRandom);
            newTimeMilliseconds = newTimeMilliseconds < MaxTimeInterval.TotalMilliseconds ? newTimeMilliseconds
                : rng.NextDouble() * (MaxTimeInterval.TotalMilliseconds * 0.2) + (MaxTimeInterval.TotalMilliseconds * 0.8);
            var interval = TimeSpan.FromMilliseconds(newTimeMilliseconds);

            Current = interval < MinTimeInterval ? MinTimeInterval : interval;
            return Current;
        }

        public override object Clone()
        {
            var clone = (SqlIncrementalIntervalEnumerator)MemberwiseClone();
#if !NET
            clone.random = new Random(Guid.NewGuid().GetHashCode());
#endif
            return clone;
        }
    }

    internal class SqlFixedIntervalEnumerator : SqlRetryIntervalBaseEnumerator
    {
        private readonly int maxRandom;
        private readonly int minRandom;
#if !NET
        private Random random = new Random(Guid.NewGuid().GetHashCode());
#endif

        public SqlFixedIntervalEnumerator(TimeSpan gapTimeInterval, TimeSpan maxTimeInterval, TimeSpan minTimeInterval)
            : base(gapTimeInterval, maxTimeInterval, minTimeInterval)
        {
            var tempMax = GapTimeInterval.TotalMilliseconds * 1.2;
            var tempMin = GapTimeInterval.TotalMilliseconds * 0.8;
            maxRandom = tempMax < int.MaxValue ? Convert.ToInt32(tempMax) : int.MaxValue;
            minRandom = tempMin < int.MaxValue ? Convert.ToInt32(tempMin) : Convert.ToInt32(int.MaxValue * 0.6);
        }

        protected override TimeSpan GetNextInterval()
        {
#if NET
            Random rng = Random.Shared;
#else
            Random rng = random;
#endif
            Current = TimeSpan.FromMilliseconds(rng.Next(minRandom, maxRandom));
            return Current;
        }

        public override object Clone()
        {
            var clone = (SqlFixedIntervalEnumerator)MemberwiseClone();
#if !NET
            clone.random = new Random(Guid.NewGuid().GetHashCode());
#endif
            return clone;
        }
    }

    internal class SqlNoneIntervalEnumerator : SqlRetryIntervalBaseEnumerator
    {
        protected override TimeSpan GetNextInterval()
        {
            return Current;
        }

        public override object Clone()
        {
            return MemberwiseClone();
        }
    }
}
