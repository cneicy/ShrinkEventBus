#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace ShrinkEventBus
{
    internal readonly struct ShrinkEventTrace
    {
        public ShrinkEventTrace(DateTime timestampUtc, Type eventType, ShrinkBusKey busKey,
            ShrinkBusOptions options, int threadId, long elapsedTimestampTicks,
            ShrinkPostResult result, bool isAsync)
        {
            TimestampUtc = timestampUtc;
            EventType = eventType;
            BusKey = busKey;
            Scheduler = options.Scheduler;
            DispatchMode = options.DispatchMode;
            ThreadId = threadId;
            ElapsedTimestampTicks = elapsedTimestampTicks;
            Result = result;
            IsAsync = isAsync;
        }

        public DateTime TimestampUtc { get; }
        public Type EventType { get; }
        public ShrinkBusKey BusKey { get; }
        public ShrinkBusSchedulerKind Scheduler { get; }
        public ShrinkDispatchMode DispatchMode { get; }
        public int ThreadId { get; }
        public long ElapsedTimestampTicks { get; }
        public ShrinkPostResult Result { get; }
        public bool IsAsync { get; }
    }

    public static class EventBus
    {
        private sealed class GlobalBusResolver : IShrinkBusResolver
        {
            public IShrinkEventBus GetBus(ShrinkBusKey key)
            {
                if (TryGetBus(key, out var bus))
                    return bus;
                throw new KeyNotFoundException($"Bus '{key}' is not registered.");
            }

            public bool TryGetBus(ShrinkBusKey key, out IShrinkEventBus bus) =>
                EventBus.TryGetBus(key, out bus);
        }

        private static readonly ConcurrentDictionary<ShrinkBusKey, IShrinkEventBus> Buses = new();
        internal static readonly IShrinkBusResolver Resolver = new GlobalBusResolver();
        private static readonly IShrinkEventBus DefaultBus = CreateDefaultBus();
        private static Action<IShrinkEvent, Type, ShrinkBusKey>? _posted;
        private static Action<ShrinkEventTrace>? _detailedPosted;
        private static readonly object DetailedObserverGate = new();
        private static Action<ShrinkEventTrace>[]? _detailedObserverSnapshot;

        internal static event Action<IShrinkEvent, Type, ShrinkBusKey> Posted
        {
            add
            {
                _posted += value;
            }
            remove
            {
                _posted -= value;
            }
        }

        internal static bool HasPostedObservers
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref _posted) != null;
        }

        internal static event Action<ShrinkEventTrace> DetailedPosted
        {
            add
            {
                lock (DetailedObserverGate)
                {
                    _detailedPosted += value;
                    PublishDetailedObserverSnapshot();
                }
            }
            remove
            {
                lock (DetailedObserverGate)
                {
                    _detailedPosted -= value;
                    PublishDetailedObserverSnapshot();
                }
            }
        }

        private static void PublishDetailedObserverSnapshot()
        {
            var invocationList = _detailedPosted?.GetInvocationList();
            Action<ShrinkEventTrace>[]? snapshot = null;
            if (invocationList != null)
            {
                snapshot = new Action<ShrinkEventTrace>[invocationList.Length];
                for (var i = 0; i < snapshot.Length; i++)
                    snapshot[i] = (Action<ShrinkEventTrace>)invocationList[i];
            }
            Volatile.Write(ref _detailedObserverSnapshot, snapshot);
        }

        internal static bool HasDetailedPostedObservers
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref _detailedObserverSnapshot) != null;
        }

        public static IShrinkEventBus Default => DefaultBus;

        public static IShrinkEventBus CreateBus(ShrinkBusKey key, ShrinkBusOptions options)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));

            var bus = BuildBus(key, options);
            if (!Buses.TryAdd(key, bus))
            {
                bus.Dispose();
                throw new InvalidOperationException($"Bus '{key}' is already registered.");
            }
            ShrinkStaticBindingRegistry.AttachForBus(key, Resolver);
            return bus;
        }

        public static IShrinkEventBus GetOrCreateBus(ShrinkBusKey key, ShrinkBusOptions options)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            var bus = Buses.GetOrAdd(key, busKey => BuildBus(busKey, options));
            ShrinkStaticBindingRegistry.AttachForBus(key, Resolver);
            return bus;
        }

        public static bool TryGetBus(ShrinkBusKey key, out IShrinkEventBus bus) =>
            Buses.TryGetValue(key, out bus!);

        public static bool RemoveBus(ShrinkBusKey key)
        {
            if (key == ShrinkBusKey.Game || !Buses.TryRemove(key, out var bus))
                return false;
            ShrinkStaticBindingRegistry.DetachBus(key);
            bus.Dispose();
            return true;
        }

        public static ShrinkPostResult Post<TEvent>(in TEvent eventData)
            where TEvent : IShrinkEvent => DefaultBus.Post(in eventData);

        public static UniTask<ShrinkPostResult> PostAsync<TEvent>(TEvent eventData,
            CancellationToken cancellationToken = default)
            where TEvent : IShrinkEvent => DefaultBus.PostAsync(eventData, cancellationToken);

        public static ShrinkPostResult PostDeferred<TEvent>(IShrinkEventBus bus, TEvent eventData)
            where TEvent : IShrinkEvent
        {
            if (bus == null)
                throw new ArgumentNullException(nameof(bus));
            return bus is ShrinkEventBusInstance instance
                ? instance.PostDeferred(in eventData)
                : ShrinkPostResult.Rejected(ShrinkPostFailure.DeferredUnsupported);
        }

        public static IDisposable ObserveDiagnostics(Action<ShrinkEventDiagnostic> observer)
        {
            if (observer == null)
                throw new ArgumentNullException(nameof(observer));

            void Handler(ShrinkEventTrace trace) => observer(new ShrinkEventDiagnostic(
                trace.TimestampUtc, trace.EventType, trace.BusKey, trace.Scheduler,
                trace.DispatchMode, trace.ThreadId, trace.ElapsedTimestampTicks,
                trace.Result, trace.IsAsync));

            DetailedPosted += Handler;
            return new DiagnosticSubscription(Handler);
        }

        public static IDisposable Attach(object target, ShrinkBusKey? defaultBus = null)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            if (target is not IShrinkGeneratedSubscriber generated)
                throw new InvalidOperationException(
                    $"Type {target.GetType().FullName} has no generated [ShrinkSubscribe] binding.");
            return generated.AttachGenerated(Resolver, defaultBus ?? ShrinkBusKey.Game);
        }

        public static IReadOnlyList<(Type EventType, System.Reflection.MethodInfo Handler)> CaptureBindings(IShrinkEventBus bus)
        {
            if (bus is ShrinkEventBusInstance instance) return instance.CaptureBindings();
            throw new NotSupportedException("This event bus does not expose binding diagnostics.");
        }

        public static IReadOnlyList<IShrinkEventBus> CaptureNamedBuses() => new List<IShrinkEventBus>(Buses.Values);

        internal static IReadOnlyList<(ShrinkBusKey Key, ShrinkBusOptions Options, int Subscribers)> Snapshot()
        {
            var snapshot = new List<(ShrinkBusKey, ShrinkBusOptions, int)>(Buses.Count);
            foreach (var pair in Buses)
            {
                var subscribers = pair.Value is ShrinkEventBusInstance instance
                    ? instance.SubscriberCount
                    : 0;
                snapshot.Add((pair.Key, pair.Value.Options, subscribers));
            }
            return snapshot;
        }

        private static IShrinkEventBus CreateDefaultBus()
        {
            var bus = BuildBus(ShrinkBusKey.Game, ShrinkBusOptions.MainThread());
            Buses[ShrinkBusKey.Game] = bus;
            ShrinkStaticBindingRegistry.AttachForBus(ShrinkBusKey.Game, Resolver);
            return bus;
        }

        private static IShrinkEventBus BuildBus(ShrinkBusKey key, ShrinkBusOptions options) =>
            new ShrinkEventBusBuilder()
                .WithKey(key)
                .WithOptions(options)
                .WithPostObserver(NotifyPostedObject)
                .Build();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void NotifyPostedObject(IShrinkEvent eventData, Type eventType, ShrinkBusKey key)
        {
            _posted?.Invoke(eventData, eventType, key);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void NotifyDetailedPosted(ShrinkEventTrace trace)
        {
            var observers = Volatile.Read(ref _detailedObserverSnapshot);
            if (observers == null)
                return;
            for (var i = 0; i < observers.Length; i++)
            {
                try
                {
                    observers[i](trace);
                }
                catch (Exception exception)
                {
#if UNITY_5_3_OR_NEWER
                    UnityEngine.Debug.LogException(exception);
#else
                    System.Diagnostics.Trace.TraceError(exception.ToString());
#endif
                }
            }
        }

        private sealed class DiagnosticSubscription : IDisposable
        {
            private Action<ShrinkEventTrace>? _handler;

            public DiagnosticSubscription(Action<ShrinkEventTrace> handler)
            {
                _handler = handler;
            }

            public void Dispose()
            {
                var handler = Interlocked.Exchange(ref _handler, null);
                if (handler != null)
                    DetailedPosted -= handler;
            }
        }
    }
}
