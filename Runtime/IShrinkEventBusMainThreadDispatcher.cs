#if UNITY_5_3_OR_NEWER
using System;

namespace ShrinkEventBus
{
    public interface IShrinkEventBusMainThreadDispatcher
    {
        bool IsMainThread { get; }
        bool TryPost(Action action);
    }
}
#endif
