using System;
using System.Threading.Tasks;
using Verse;

namespace Multiplayer.Client.Util;

public static class LongEventTask
{
    public static Task ContinueInLongEvent(string textKey, bool async)
    {
        TaskCompletionSource<object> source = new();
        LongEventHandler.QueueLongEvent(
            () => source.SetResult(null),
            textKey,
            async,
            null
        );
        return source.Task;
    }

    // Runs action directly inside the queued long event so work never escapes
    // via an ambient SynchronizationContext (e.g. RimBridge's scheduler).
    public static Task<T> RunInLongEvent<T>(Func<T> action, string textKey, bool async)
    {
        TaskCompletionSource<T> source = new();
        LongEventHandler.QueueLongEvent(
            () =>
            {
                try
                {
                    source.SetResult(action());
                }
                catch (Exception e)
                {
                    source.SetException(e);
                }
            },
            textKey,
            async,
            null
        );
        return source.Task;
    }
}
