#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace ShrinkEventBus
{
    internal class ShrinkEventBusInstance : IShrinkEventBus
    {
        private readonly object _channelGate = new();
        private IShrinkEventChannel?[] _channels = Array.Empty<IShrinkEventChannel?>();
        internal event Action<IShrinkEvent, Type>? Delivered;
        private readonly bool _isInline;
        private readonly IShrinkBusScheduler _scheduler;
        private int _disposed;
        private long _nextSubscriptionId;
        private int _subscriberCount;

        public ShrinkEventBusInstance(ShrinkEventBusBuilder builder)
        {
            if (builder == null)
                throw new ArgumentNullException(nameof(builder));

            Key = builder.Key;
            Options = builder.Options.CloneValidated();
            _scheduler = ShrinkBusSchedulerFactory.Create(Options, Key.Id);
            _isInline = Options.Scheduler == ShrinkBusSchedulerKind.Inline;
        }

        internal int SubscriberCount => Math.Max(0, Volatile.Read(ref _subscriberCount));

        protected bool IsDisposed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref _disposed) != 0;
        }

        public ShrinkBusKey Key { get; }
        public ShrinkBusOptions Options { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public virtual ShrinkPostResult Post<TEvent>(in TEvent eventData) where TEvent : IShrinkEvent
        {
            if (!typeof(TEvent).IsValueType && eventData is null)
                throw new ArgumentNullException(nameof(eventData));
            if (Volatile.Read(ref _disposed) != 0)
                return TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.BusStopped), false);

            if (_isInline || _scheduler.IsOnSchedulerThread)
                return Dispatch(in eventData);

            return PostScheduled(in eventData);
        }

        public virtual UniTask<ShrinkPostResult> PostAsync<TEvent>(TEvent eventData,
            CancellationToken cancellationToken = default) where TEvent : IShrinkEvent
            => PostAsync(eventData, cancellationToken, true);

        // Carry origin through the scheduler. A network delivery must not echo on a later pump.
        internal UniTask<ShrinkPostResult> PostAsync<TEvent>(TEvent eventData, CancellationToken cancellationToken,
            bool notifyObservers) where TEvent : IShrinkEvent
        {
            if (!typeof(TEvent).IsValueType && eventData is null)
                throw new ArgumentNullException(nameof(eventData));
            if (Volatile.Read(ref _disposed) != 0)
                return UniTask.FromResult(TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.BusStopped), true));
            if (cancellationToken.IsCancellationRequested)
                return UniTask.FromResult(TraceWithoutDispatch(in eventData,
                    new ShrinkPostResult(true, false, false, ShrinkPostFailure.Canceled), true));

            if (_isInline || _scheduler.IsOnSchedulerThread)
                return DispatchAsync(eventData, cancellationToken, notifyObservers);

            return PostScheduledAsync(eventData, cancellationToken, notifyObservers);
        }

        public IDisposable Attach(object target)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            if (target is not IShrinkGeneratedSubscriber generated)
                throw new InvalidOperationException(
                    $"Type {target.GetType().FullName} has no generated [ShrinkSubscribe] binding.");
            return generated.AttachGenerated(new SingleBusResolver(this), Key);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _scheduler.Dispose();
            ClearChannels();
        }

        internal ShrinkPostResult PostDeferred<TEvent>(in TEvent eventData) where TEvent : IShrinkEvent
        {
            if (!typeof(TEvent).IsValueType && eventData is null)
                throw new ArgumentNullException(nameof(eventData));
            if (Volatile.Read(ref _disposed) != 0)
                return TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.BusStopped), false);
            if (Options.Scheduler != ShrinkBusSchedulerKind.MainThread || !_scheduler.SupportsDeferred)
                return TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.DeferredUnsupported), false);

            var queuedEvent = eventData;
            var status = _scheduler.TryPostDeferred(() => Dispatch(in queuedEvent));
            if (status == ShrinkDeferredPostStatus.Accepted) return new ShrinkPostResult(true, false, false);
            var failure = status switch
            {
                ShrinkDeferredPostStatus.Unsupported => ShrinkPostFailure.DeferredUnsupported,
                ShrinkDeferredPostStatus.Stopped => ShrinkPostFailure.BusStopped,
                ShrinkDeferredPostStatus.SchedulerRejected => ShrinkPostFailure.SchedulerRejected,
                _ => ShrinkPostFailure.QueueFull
            };
            return TraceWithoutDispatch(in eventData, ShrinkPostResult.Rejected(failure), false);
        }

        private ShrinkPostResult PostScheduled<TEvent>(in TEvent eventData) where TEvent : IShrinkEvent
        {
            var queuedEvent = eventData;
            if (_scheduler.TryPost(() => Dispatch(in queuedEvent)))
                return new ShrinkPostResult(true, false, false);
            return TraceWithoutDispatch(in eventData,
                ShrinkPostResult.Rejected(ShrinkPostFailure.QueueFull), false);
        }

        private async UniTask<ShrinkPostResult> PostScheduledAsync<TEvent>(TEvent eventData,
            CancellationToken cancellationToken, bool notifyObservers) where TEvent : IShrinkEvent
        {
            var result = default(ShrinkPostResult);
            var dispatchStarted = false;
            try
            {
                await _scheduler.PostAsync(async () =>
                {
                    dispatchStarted = true;
                    result = await DispatchAsync(eventData, cancellationToken, notifyObservers);
                }, cancellationToken);
                return result;
            }
            catch (ShrinkQueueFullException)
            {
                return TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.QueueFull), true);
            }
            catch (ObjectDisposedException)
            {
                return TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.BusStopped), true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var canceled = new ShrinkPostResult(true, false, false, ShrinkPostFailure.Canceled);
                return dispatchStarted ? canceled : TraceWithoutDispatch(in eventData, canceled, true);
            }
        }

        internal IDisposable SubscribeGenerated<TEvent>(Action<TEvent> handler,
            ShrinkSubscribeDescriptor descriptor) where TEvent : IShrinkEvent
        {
            lock (_channelGate)
            {
                var subscriptionId = ++_nextSubscriptionId;
                var channel = GetOrCreateChannel<TEvent>();
                channel.Add(subscriptionId, subscriptionId, handler, descriptor);
                _subscriberCount++;
                return new EventSubscription(this, subscriptionId);
            }
        }

        internal IDisposable SubscribeGenerated<TEvent>(ShrinkAsyncEventHandler<TEvent> handler,
            ShrinkSubscribeDescriptor descriptor) where TEvent : IShrinkEvent
        {
            lock (_channelGate)
            {
                var subscriptionId = ++_nextSubscriptionId;
                var channel = GetOrCreateChannel<TEvent>();
                channel.Add(subscriptionId, subscriptionId, handler, descriptor);
                _subscriberCount++;
                return new EventSubscription(this, subscriptionId);
            }
        }

        internal IReadOnlyList<(Type EventType, MethodInfo Handler)> CaptureBindings()
        {
            var bindings = new List<(Type, MethodInfo)>();
            lock (_channelGate)
            {
                foreach (var channel in _channels) channel?.CaptureBindings(bindings);
            }

            return bindings;
        }

        internal async UniTask ShutdownAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            await _scheduler.ShutdownAsync(Options.DrainOnShutdown, Options.ShutdownTimeout);
            ClearChannels();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected ShrinkPostResult Dispatch<TEvent>(in TEvent eventData) where TEvent : IShrinkEvent
        {
            if (EventBus.HasDetailedPostedObservers)
                return DispatchObserved(in eventData);

            var channel = FindChannel<TEvent>();
            var result = channel == null
                ? new ShrinkPostResult(true, false, false)
                : channel.Post(in eventData);
            Delivered?.Invoke(eventData, typeof(TEvent));
            return result;
        }

        protected async UniTask<ShrinkPostResult> DispatchAsync<TEvent>(TEvent eventData,
            CancellationToken cancellationToken, bool notifyObservers = true) where TEvent : IShrinkEvent
        {
            if (EventBus.HasDetailedPostedObservers)
                return await DispatchAsyncObserved(eventData, cancellationToken, notifyObservers);

            var channel = FindChannel<TEvent>();

            var result = channel == null
                ? ShrinkPostResult.Completed(false)
                : await channel.PostAsync(eventData, Options.DispatchMode, cancellationToken);
            if (notifyObservers) Delivered?.Invoke(eventData, typeof(TEvent));
            return result;
        }

        private ShrinkPostResult DispatchObserved<TEvent>(in TEvent eventData) where TEvent : IShrinkEvent
        {
            var startedAt = Stopwatch.GetTimestamp();
            var threadId = Thread.CurrentThread.ManagedThreadId;
            var channel = FindChannel<TEvent>();
            ShrinkPostResult result;
            try
            {
                result = channel == null
                    ? new ShrinkPostResult(true, false, false)
                    : channel.Post(in eventData);
            }
            catch
            {
                var failedResult = new ShrinkPostResult(true, channel != null,
                    eventData is IShrinkCancelableEvent cancelable && cancelable.IsCanceled,
                    ShrinkPostFailure.HandlerException);
                EventBus.NotifyDetailedPosted(new ShrinkEventTrace(DateTime.UtcNow, typeof(TEvent), Key,
                    Options, threadId, Stopwatch.GetTimestamp() - startedAt, failedResult, false));
                throw;
            }

            var elapsedTicks = Stopwatch.GetTimestamp() - startedAt;
            Delivered?.Invoke(eventData, typeof(TEvent));
            EventBus.NotifyDetailedPosted(new ShrinkEventTrace(DateTime.UtcNow, typeof(TEvent), Key,
                Options, threadId, elapsedTicks, result, false));
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected ShrinkPostResult TraceWithoutDispatch<TEvent>(in TEvent eventData,
            ShrinkPostResult result, bool isAsync) where TEvent : IShrinkEvent
        {
            if (EventBus.HasDetailedPostedObservers)
                EventBus.NotifyDetailedPosted(new ShrinkEventTrace(DateTime.UtcNow, typeof(TEvent), Key,
                    Options, Thread.CurrentThread.ManagedThreadId, 0L, result, isAsync));
            return result;
        }

        private async UniTask<ShrinkPostResult> DispatchAsyncObserved<TEvent>(TEvent eventData,
            CancellationToken cancellationToken, bool notifyObservers) where TEvent : IShrinkEvent
        {
            var startedAt = Stopwatch.GetTimestamp();
            var threadId = Thread.CurrentThread.ManagedThreadId;
            var channel = FindChannel<TEvent>();
            ShrinkPostResult result;
            try
            {
                result = channel == null
                    ? ShrinkPostResult.Completed(false)
                    : await channel.PostAsync(eventData, Options.DispatchMode, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var canceledResult = new ShrinkPostResult(true, channel != null, false,
                    ShrinkPostFailure.Canceled);
                EventBus.NotifyDetailedPosted(new ShrinkEventTrace(DateTime.UtcNow, typeof(TEvent), Key,
                    Options, threadId, Stopwatch.GetTimestamp() - startedAt, canceledResult, true));
                throw;
            }
            catch
            {
                var failedResult = new ShrinkPostResult(true, channel != null,
                    eventData is IShrinkCancelableEvent cancelable && cancelable.IsCanceled,
                    ShrinkPostFailure.HandlerException);
                EventBus.NotifyDetailedPosted(new ShrinkEventTrace(DateTime.UtcNow, typeof(TEvent), Key,
                    Options, threadId, Stopwatch.GetTimestamp() - startedAt, failedResult, true));
                throw;
            }

            var elapsedTicks = Stopwatch.GetTimestamp() - startedAt;
            if (notifyObservers) Delivered?.Invoke(eventData, typeof(TEvent));
            EventBus.NotifyDetailedPosted(new ShrinkEventTrace(DateTime.UtcNow, typeof(TEvent), Key,
                Options, threadId, elapsedTicks, result, true));
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ShrinkEventChannel<TEvent>? FindChannel<TEvent>() where TEvent : IShrinkEvent
        {
            var slots = Volatile.Read(ref _channels);
            var index = ShrinkEventTypeIndex.For<TEvent>.Index;
            return index < slots.Length ? (ShrinkEventChannel<TEvent>?)Volatile.Read(ref slots[index]) : null;
        }

        private ShrinkEventChannel<TEvent> GetOrCreateChannel<TEvent>() where TEvent : IShrinkEvent
        {
            if (IsDisposed) throw new ObjectDisposedException(nameof(ShrinkEventBusInstance));
            var index = ShrinkEventTypeIndex.For<TEvent>.Index;
            var slots = _channels;
            if (index >= slots.Length)
            {
                Array.Resize(ref slots, Math.Max(index + 1, Math.Max(4, slots.Length * 2)));
                Volatile.Write(ref _channels, slots);
            }
            if (slots[index] is ShrinkEventChannel<TEvent> existing) return existing;
            var channel = new ShrinkEventChannel<TEvent>();
            Volatile.Write(ref slots[index], channel);
            return channel;
        }

        private void UnregisterSubscription(long subscriptionId)
        {
            lock (_channelGate)
            {
                foreach (var channel in _channels)
                    if (channel != null && channel.RemoveSubscription(subscriptionId))
                    {
                        Interlocked.Decrement(ref _subscriberCount);
                        break;
                    }
            }
        }

        private void ClearChannels()
        {
            lock (_channelGate)
            {
                foreach (var channel in _channels) channel?.Clear();
                Volatile.Write(ref _channels, Array.Empty<IShrinkEventChannel?>());
                Delivered = null;
                Volatile.Write(ref _subscriberCount, 0);
            }
        }

        private sealed class SingleBusResolver : IShrinkBusResolver
        {
            private readonly IShrinkEventBus _bus;

            public SingleBusResolver(IShrinkEventBus bus)
            {
                _bus = bus;
            }

            public IShrinkEventBus GetBus(ShrinkBusKey key)
            {
                return key == _bus.Key
                    ? _bus
                    : throw new KeyNotFoundException($"Bus '{key}' is not available from '{_bus.Key}'.");
            }

            public bool TryGetBus(ShrinkBusKey key, out IShrinkEventBus bus)
            {
                bus = _bus;
                return key == _bus.Key;
            }
        }

        private sealed class EventSubscription : IDisposable
        {
            private readonly long _subscriptionId;
            private ShrinkEventBusInstance? _owner;

            public EventSubscription(ShrinkEventBusInstance owner, long subscriptionId)
            {
                _owner = owner;
                _subscriptionId = subscriptionId;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _owner, null)?.UnregisterSubscription(_subscriptionId);
            }
        }
    }

    internal sealed class ShrinkInlineEventBusInstance : ShrinkEventBusInstance
    {
        public ShrinkInlineEventBusInstance(ShrinkEventBusBuilder builder) : base(builder)
        {
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override ShrinkPostResult Post<TEvent>(in TEvent eventData)
        {
            if (!typeof(TEvent).IsValueType && eventData is null)
                throw new ArgumentNullException(nameof(eventData));
            if (IsDisposed)
                return TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.BusStopped), false);
            return Dispatch(in eventData);
        }

        public override UniTask<ShrinkPostResult> PostAsync<TEvent>(TEvent eventData,
            CancellationToken cancellationToken = default)
        {
            if (!typeof(TEvent).IsValueType && eventData is null)
                throw new ArgumentNullException(nameof(eventData));
            if (IsDisposed)
                return UniTask.FromResult(TraceWithoutDispatch(in eventData,
                    ShrinkPostResult.Rejected(ShrinkPostFailure.BusStopped), true));
            if (cancellationToken.IsCancellationRequested)
                return UniTask.FromResult(TraceWithoutDispatch(in eventData,
                    new ShrinkPostResult(true, false, false, ShrinkPostFailure.Canceled), true));
            return DispatchAsync(eventData, cancellationToken);
        }
    }
}
