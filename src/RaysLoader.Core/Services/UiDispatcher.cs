namespace RaysLoader.Services;

public interface IUiDispatcher
{
    void Enqueue(Action action);

    /// <summary>Runs an action after the current one, also when the caller is on the UI thread already.</summary>
    void Post(Action action) => Enqueue(action);

    /// <summary>
    /// Shows the progress of a running download. Every update has to be complete by itself, because one
    /// that is not shown yet can be replaced by the next. It is never shown after a later <see cref="Enqueue"/>.
    /// </summary>
    void EnqueueProgress(Action update) => Enqueue(update);
}

/// <summary>The UI thread has stopped, so an update cannot be shown any more.</summary>
public sealed class UiDispatcherShutdownException() : InvalidOperationException("The UI dispatcher is shutting down.");

public sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public void Enqueue(Action action) => action();
}
