namespace RaysLoader.Services;

public interface IUiDispatcher
{
    void Enqueue(Action action);
}

/// <summary>The UI thread has stopped, so an update cannot be shown any more.</summary>
public sealed class UiDispatcherShutdownException() : InvalidOperationException("The UI dispatcher is shutting down.");

public sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public void Enqueue(Action action) => action();
}
