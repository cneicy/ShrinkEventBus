#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace ShrinkEventBus
{
    public delegate UniTask ShrinkAsyncEventHandler<in TEvent>(TEvent eventData,
        CancellationToken cancellationToken) where TEvent : IShrinkEvent;

    internal interface IShrinkEventChannel
    {
        int Count { get; }
        void CaptureBindings(List<(Type EventType, MethodInfo Handler)> bindings);
        bool RemoveSubscription(long subscriptionId);
        void Clear();
    }

    internal static class ShrinkEventTypeIndex
    {
        private static int _last = -1;

        internal static class For<T> where T : IShrinkEvent
        {
            internal static readonly int Index = Interlocked.Increment(ref _last);
        }
    }

    internal sealed class ShrinkEventChannel<TEvent> : IShrinkEventChannel
        where TEvent : IShrinkEvent
    {
        private static readonly bool SupportsCancellation =
            typeof(IShrinkCancelableEvent).IsAssignableFrom(typeof(TEvent));

        private readonly List<HandlerEntry> _entries = new();

        private readonly object _gate = new();
        private HandlerEntry[] _snapshot = Array.Empty<HandlerEntry>();
        private Action<TEvent>? _syncDispatcher;

        public int Count => _snapshot.Length;

        public void CaptureBindings(List<(Type EventType, MethodInfo Handler)> bindings)
        {
            var snapshot = _snapshot;
            foreach (var entry in snapshot)
            {
                var method = entry.SyncHandler?.Method ?? entry.AsyncHandler?.Method;
                if (method != null) bindings.Add((typeof(TEvent), method));
            }
        }

        public bool RemoveSubscription(long subscriptionId)
        {
            lock (_gate)
            {
                var removed = _entries.RemoveAll(entry => entry.SubscriptionId == subscriptionId) > 0;
                RebuildSnapshot();
                return removed;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _entries.Clear();
                _snapshot = Array.Empty<HandlerEntry>();
                _syncDispatcher = null;
            }
        }

        public void Add(long subscriptionId, long registrationOrder, Action<TEvent> handler,
            ShrinkSubscribeDescriptor descriptor)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            lock (_gate)
            {
                _entries.Add(new HandlerEntry
                {
                    SubscriptionId = subscriptionId,
                    RegistrationOrder = registrationOrder,
                    SyncHandler = handler,
                    Descriptor = descriptor
                });
                RebuildSnapshot();
            }
        }

        public void Add(long subscriptionId, long registrationOrder,
            ShrinkAsyncEventHandler<TEvent> handler, ShrinkSubscribeDescriptor descriptor)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            lock (_gate)
            {
                _entries.Add(new HandlerEntry
                {
                    SubscriptionId = subscriptionId,
                    RegistrationOrder = registrationOrder,
                    AsyncHandler = handler,
                    Descriptor = descriptor
                });
                RebuildSnapshot();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ShrinkPostResult Post(in TEvent eventData)
        {
            var syncDispatcher = _syncDispatcher;
            if (syncDispatcher != null)
            {
                syncDispatcher(eventData);
                return new ShrinkPostResult(true, true, false);
            }

            var snapshot = _snapshot;
            var handled = false;
            for (var i = 0; i < snapshot.Length; i++)
            {
                var entry = snapshot[i];
                if (IsCanceled(eventData) && !entry.Descriptor.ReceiveCanceled)
                    continue;

                if (entry.SyncHandler != null)
                    entry.SyncHandler(eventData);
                else if (entry.AsyncHandler != null)
                    entry.AsyncHandler(eventData, CancellationToken.None).Forget(ShrinkEventDiagnostics.LogException);
                else
                    continue;
                handled = true;
            }

            return ShrinkPostResult.Completed(handled, IsCanceled(eventData));
        }

        public async UniTask<ShrinkPostResult> PostAsync(TEvent eventData, ShrinkDispatchMode dispatchMode,
            CancellationToken cancellationToken)
        {
            var snapshot = _snapshot;
            var handled = false;
            if (dispatchMode == ShrinkDispatchMode.Parallel)
            {
                var tasks = new List<UniTask>(snapshot.Length);
                for (var i = 0; i < snapshot.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = snapshot[i];
                    if (IsCanceled(eventData) && !entry.Descriptor.ReceiveCanceled)
                        continue;

                    if (entry.SyncHandler != null)
                        entry.SyncHandler(eventData);
                    else if (entry.AsyncHandler != null)
                        tasks.Add(entry.AsyncHandler(eventData, cancellationToken));
                    else
                        continue;
                    handled = true;
                }

                if (tasks.Count > 0)
                    await UniTask.WhenAll(tasks);
            }
            else
            {
                for (var i = 0; i < snapshot.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = snapshot[i];
                    if (IsCanceled(eventData) && !entry.Descriptor.ReceiveCanceled)
                        continue;

                    if (entry.SyncHandler != null)
                        entry.SyncHandler(eventData);
                    else if (entry.AsyncHandler != null)
                        await entry.AsyncHandler(eventData, cancellationToken);
                    else
                        continue;
                    handled = true;
                }
            }

            return ShrinkPostResult.Completed(handled, IsCanceled(eventData));
        }

        private void RebuildSnapshot()
        {
            _entries.Sort(static (left, right) =>
            {
                var leftOrder = left.Descriptor.NumericPriority == 0
                    ? (int)left.Descriptor.Priority * 1000
                    : -left.Descriptor.NumericPriority;
                var rightOrder = right.Descriptor.NumericPriority == 0
                    ? (int)right.Descriptor.Priority * 1000
                    : -right.Descriptor.NumericPriority;
                var priority = leftOrder.CompareTo(rightOrder);
                return priority != 0
                    ? priority
                    : left.RegistrationOrder.CompareTo(right.RegistrationOrder);
            });
            _snapshot = _entries.ToArray();

            Action<TEvent>? dispatcher = null;
            if (!SupportsCancellation)
                for (var i = 0; i < _snapshot.Length; i++)
                {
                    var handler = _snapshot[i].SyncHandler;
                    if (handler == null)
                    {
                        dispatcher = null;
                        break;
                    }

                    dispatcher += handler;
                }

            Volatile.Write(ref _syncDispatcher, dispatcher);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsCanceled(TEvent eventData)
        {
            if (!SupportsCancellation)
                return false;
            return ((IShrinkCancelableEvent)eventData!).IsCanceled;
        }

        private sealed class HandlerEntry
        {
            public ShrinkAsyncEventHandler<TEvent>? AsyncHandler;
            public ShrinkSubscribeDescriptor Descriptor;
            public long RegistrationOrder;
            public long SubscriptionId;
            public Action<TEvent>? SyncHandler;
        }
    }
}
