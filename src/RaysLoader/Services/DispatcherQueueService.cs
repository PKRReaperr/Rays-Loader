using Microsoft.UI.Dispatching;

namespace RaysLoader.Services;

public sealed class DispatcherQueueService(DispatcherQueue dispatcherQueue) : IUiDispatcher
{
    public void Enqueue(Action action)
    {
        if (dispatcherQueue.HasThreadAccess) action();
        else Post(action);
    }

    public void Post(Action action)
    {
        if (!dispatcherQueue.TryEnqueue(() => action())) throw new UiDispatcherShutdownException();
    }
}
