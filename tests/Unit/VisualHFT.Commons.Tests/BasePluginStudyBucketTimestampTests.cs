using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VisualHFT.Commons.PluginManager;
using VisualHFT.Enums;
using VisualHFT.Model;
using VisualHFT.PluginManager;
using VisualHFT.UserSettings;
using Xunit;

namespace VisualHFT.Commons.Tests
{
    /// <summary>
    /// A study value must never be stamped before the last input it includes. When a value lands
    /// inside an aggregation bucket, the base study re-emits the bucket's stored model; that emission
    /// must carry the time of the input that produced it, not the time the bucket opened.
    ///
    /// The bucket boundary is a separate fact: the collection measures the next bucket from the
    /// stored stamp, so the stored stamp must stay at the bucket's first input, also when a
    /// subscriber throws during the in-bucket emission.
    ///
    /// The in-bucket emission hands subscribers the stored object itself, so every emission is
    /// copied inside the handler; reading it after the handler returns would read whatever the
    /// base left in the store.
    /// </summary>
    public class BasePluginStudyBucketTimestampTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 1, 5, 14, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan EmissionTimeout = TimeSpan.FromSeconds(10);

        private readonly record struct Emission(DateTime Timestamp, decimal Value, bool InBucket, DateTime BucketStart);

        /// <summary>
        /// A study at a one-second aggregation level. Its aggregation step copies the new value into
        /// the stored model (the value only: the stamp is the base's business) and then calls the
        /// base, which emits the stored model.
        /// </summary>
        private sealed class BucketProbeStudy : BasePluginStudy
        {
            private int _inAggregation;
            private readonly ConcurrentQueue<DateTime> _storedBucketStartAfterEmission = new();
            private readonly ConcurrentQueue<DateTime> _storedTimestampAfterEmission = new();
            private readonly SemaphoreSlim _storedSignal = new(0);

            public override event EventHandler<decimal> OnAlertTriggered
            {
                add { }
                remove { }
            }

            public override string Name { get; set; } = "BucketProbe";
            public override string Version { get; set; } = "1.0";
            public override string Description { get; set; } = "Probe that aggregates values in one-second buckets";
            public override string Author { get; set; } = "Test";
            public override ISetting Settings { get; set; }
            public override Action CloseSettingWindow { get; set; } = () => { };
            public override string TileTitle { get; set; } = "Probe";
            public override string TileToolTip { get; set; } = "Probe that aggregates values in one-second buckets";

            /// <summary>True while the base emits from inside the aggregation step.</summary>
            public bool IsEmittingInBucket => Volatile.Read(ref _inAggregation) == 1;

            public void Push(DateTime at, decimal value) => AddCalculation(new BaseStudyModel { Timestamp = at, Value = value });

            /// <summary>Calls the base aggregation step directly with an empty collection, as an override could.</summary>
            public void AggregateIntoEmptyCollection(DateTime at, decimal value) =>
                base.onDataAggregation(new List<BaseStudyModel>(), new BaseStudyModel { Timestamp = at, Value = value }, 1);

            /// <summary>
            /// The stored model's BucketStart, read once the base's in-bucket emission has returned, one entry per
            /// in-bucket value. Waits for <paramref name="count"/> entries.
            /// </summary>
            public List<DateTime> WaitForStoredBucketStarts(int count)
            {
                for (int i = 0; i < count; i++)
                    Assert.True(_storedSignal.Wait(EmissionTimeout), $"Only {i} of {count} in-bucket emissions returned within {EmissionTimeout.TotalSeconds:F0} s.");
                return _storedBucketStartAfterEmission.ToList();
            }

            /// <summary>The stored model's stamp, read once the base's in-bucket emission has returned; call after <see cref="WaitForStoredBucketStarts"/>.</summary>
            public List<DateTime> StoredTimestamps() => _storedTimestampAfterEmission.ToList();

            protected override void onDataAggregation(List<BaseStudyModel> dataCollection, BaseStudyModel newItem, int lastItemAggregationCount)
            {
                var stored = dataCollection.LastOrDefault();
                if (stored != null)
                    stored.Value = newItem.Value;
                Volatile.Write(ref _inAggregation, 1);
                try
                {
                    base.onDataAggregation(dataCollection, newItem, lastItemAggregationCount);
                }
                finally
                {
                    Volatile.Write(ref _inAggregation, 0);
                    if (stored != null)
                    {
                        _storedBucketStartAfterEmission.Enqueue(stored.BucketStart);
                        _storedTimestampAfterEmission.Enqueue(stored.Timestamp);
                        _storedSignal.Release();
                    }
                }
            }

            protected override void LoadSettings() => Settings = new ProbeStudySetting();

            protected override void SaveSettings() { }

            protected override void InitializeDefaultSettings() => Settings = new ProbeStudySetting();

            public override object GetUISettings() => null;
        }

        private sealed class ProbeStudySetting : ISetting
        {
            public string Symbol { get; set; } = "TEST";
            public Provider Provider { get; set; } = new Provider { ProviderCode = 1, ProviderName = "Test" };
            public AggregationLevel AggregationLevel { get; set; } = AggregationLevel.S1;
        }

        /// <summary>Starts the probe and records every emission, copied inside the handler.</summary>
        private sealed class Harness : IAsyncDisposable
        {
            private readonly ConcurrentQueue<Emission> _emissions = new();
            private readonly SemaphoreSlim _signal = new(0);
            public BucketProbeStudy Study { get; } = new BucketProbeStudy();

            private Harness()
            {
                Study.OnCalculated += (_, m) =>
                {
                    if (m == null)
                        return;
                    _emissions.Enqueue(new Emission(m.Timestamp, m.Value, Study.IsEmittingInBucket, m.BucketStart));
                    _signal.Release();
                };
            }

            public static async Task<Harness> StartAsync()
            {
                var h = new Harness();
                await h.Study.StartAsync();
                return h;
            }

            public List<Emission> WaitFor(int count)
            {
                for (int i = 0; i < count; i++)
                    Assert.True(_signal.Wait(EmissionTimeout), $"Only {i} of {count} emissions arrived within {EmissionTimeout.TotalSeconds:F0} s.");
                return _emissions.ToList();
            }

            public async ValueTask DisposeAsync()
            {
                await Study.StopAsync();
                Study.Dispose();
            }
        }

        [Fact]
        public async Task ValueInsideABucket_IsEmittedWithItsOwnInputTime()
        {
            await using var h = await Harness.StartAsync();

            h.Study.Push(T0, 1m);
            h.Study.Push(T0.AddMilliseconds(100), 2m);
            var emissions = h.WaitFor(2);

            Assert.False(emissions[0].InBucket, "the first value must open the bucket.");
            Assert.Equal(T0, emissions[0].Timestamp);
            Assert.True(emissions[1].InBucket, "a value 100 ms after the first must land inside the one-second bucket.");
            Assert.Equal(2m, emissions[1].Value);
            Assert.Equal(T0.AddMilliseconds(100), emissions[1].Timestamp);
        }

        [Fact]
        public async Task ValueOneSpanAfterTheBucketStart_OpensANewBucket()
        {
            await using var h = await Harness.StartAsync();

            h.Study.Push(T0, 1m);
            h.Study.Push(T0.AddMilliseconds(100), 2m);
            h.Study.Push(T0.AddMilliseconds(1000), 3m);
            var emissions = h.WaitFor(3);

            // The boundary is measured from the bucket's first input (T0), not from the newer in-bucket value.
            var third = emissions[2];
            Assert.False(third.InBucket, "a value one full span after the bucket's first input must open a new bucket.");
            Assert.Equal(3m, third.Value);
            Assert.Equal(T0.AddMilliseconds(1000), third.Timestamp);
        }

        [Fact]
        public async Task SubscriberThrowsOnAnInBucketValue_TheBucketBoundaryDoesNotMove()
        {
            await using var h = await Harness.StartAsync();
            int thrown = 0;
            // Subscribed after the recorder, so the recorder still sees the in-bucket emission.
            h.Study.OnCalculated += (_, _) =>
            {
                if (h.Study.IsEmittingInBucket && Interlocked.Exchange(ref thrown, 1) == 0)
                    throw new InvalidOperationException("faulting subscriber");
            };

            h.Study.Push(T0, 1m);
            h.Study.Push(T0.AddMilliseconds(100), 2m);
            h.Study.Push(T0.AddMilliseconds(1000), 3m);
            var emissions = h.WaitFor(3);

            Assert.Equal(1, Volatile.Read(ref thrown));
            var third = emissions[2];
            Assert.False(third.InBucket, "after a subscriber threw inside the bucket, the next value one span after the bucket's first input must still open a new bucket.");
            Assert.Equal(T0.AddMilliseconds(1000), third.Timestamp);
        }

        [Fact]
        public async Task ValueInsideABucket_CarriesTheBucketStart()
        {
            await using var h = await Harness.StartAsync();

            h.Study.Push(T0, 1m);
            h.Study.Push(T0.AddMilliseconds(100), 2m);
            var emissions = h.WaitFor(2);

            Assert.True(emissions[1].InBucket, "a value 100 ms after the first must land inside the one-second bucket.");
            Assert.Equal(T0, emissions[1].BucketStart);
        }

        [Fact]
        public async Task InBucketEmissionReturns_TheStoredValueHasNoBucketStart()
        {
            await using var h = await Harness.StartAsync();

            h.Study.Push(T0, 1m);
            h.Study.Push(T0.AddMilliseconds(100), 2m);
            h.Study.Push(T0.AddMilliseconds(200), 3m);
            var storedAfter = h.Study.WaitForStoredBucketStarts(2);

            Assert.Equal(new[] { default(DateTime), default(DateTime) }, storedAfter);
        }

        [Fact]
        public async Task ValueThatOpensABucket_CarriesNoBucketStart()
        {
            await using var h = await Harness.StartAsync();

            h.Study.Push(T0, 1m);
            h.Study.Push(T0.AddMilliseconds(100), 2m);
            h.Study.Push(T0.AddMilliseconds(1000), 3m);
            var emissions = h.WaitFor(3);

            Assert.False(emissions[0].InBucket, "the first value must open the bucket.");
            Assert.Equal(default, emissions[0].BucketStart);
            Assert.False(emissions[2].InBucket, "a value one full span after the bucket's first input must open a new bucket.");
            Assert.Equal(default, emissions[2].BucketStart);
        }

        [Fact]
        public async Task NoSubscriber_InBucketValues_TheStoredValueKeepsTheBucketStart()
        {
            // No OnCalculated subscriber: the base still stamps and restores the stored value around the (empty) raise.
            var study = new BucketProbeStudy();
            await study.StartAsync();
            try
            {
                study.Push(T0, 1m);
                study.Push(T0.AddMilliseconds(100), 2m);
                study.Push(T0.AddMilliseconds(200), 3m);
                var storedBucketStarts = study.WaitForStoredBucketStarts(2);

                Assert.Equal(new[] { T0, T0 }, study.StoredTimestamps());
                Assert.Equal(new[] { default(DateTime), default(DateTime) }, storedBucketStarts);
            }
            finally
            {
                await study.StopAsync();
                study.Dispose();
            }
        }

        [Fact]
        public void EmptyCollection_TheBaseEmitsNothingAndDoesNotThrow()
        {
            // The base aggregation step is protected and every study override forwards the collection it was given;
            // with no stored value there is no bucket to stamp, so nothing is raised.
            using var study = new BucketProbeStudy();
            int raised = 0;
            study.OnCalculated += (_, _) => Interlocked.Increment(ref raised);

            var error = Record.Exception(() => study.AggregateIntoEmptyCollection(T0, 1m));

            Assert.Null(error);
            Assert.Equal(0, Volatile.Read(ref raised));
        }

        [Fact]
        public void CopyFrom_CarriesTheBucketStart()
        {
            var source = new BaseStudyModel { Timestamp = T0.AddMilliseconds(100), BucketStart = T0, Value = 2m };
            var copy = new BaseStudyModel();

            copy.copyFrom(source);

            Assert.Equal(T0, copy.BucketStart);
            Assert.Equal(T0.AddMilliseconds(100), copy.Timestamp);
        }

        [Fact]
        public void Reset_ClearsTheBucketStart()
        {
            var model = new BaseStudyModel { Timestamp = T0.AddMilliseconds(100), BucketStart = T0, Value = 2m };

            model.Reset();

            Assert.Equal(default, model.BucketStart);
        }
    }
}
