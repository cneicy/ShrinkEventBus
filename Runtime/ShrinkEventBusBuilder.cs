#nullable enable

using System;

namespace ShrinkEventBus
{
    public sealed class ShrinkEventBusBuilder
    {
        internal ShrinkBusKey Key { get; private set; } = ShrinkBusKey.Game;
        internal ShrinkBusOptions Options { get; private set; } = ShrinkBusOptions.Inline();

        public ShrinkEventBusBuilder WithKey(ShrinkBusKey key)
        {
            Key = key;
            return this;
        }

        public ShrinkEventBusBuilder WithOptions(ShrinkBusOptions options)
        {
            Options = (options ?? throw new ArgumentNullException(nameof(options))).CloneValidated();
            return this;
        }

        public IShrinkEventBus Build()
        {
            return Options.Scheduler == ShrinkBusSchedulerKind.Inline
                ? new ShrinkInlineEventBusInstance(this)
                : new ShrinkEventBusInstance(this);
        }
    }
}
