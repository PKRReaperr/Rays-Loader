using Microsoft.Extensions.DependencyInjection;

namespace RaysLoader.Services;

/// <summary>
/// A service that belongs to one owner, such as a dialog or a page. Disposing it also
/// disposes everything created for it. Resolving a disposable service from the app's root
/// provider instead would keep it, and all it references, until the app exits.
/// </summary>
public sealed class OwnedService<T> : IDisposable where T : notnull
{
    private readonly IServiceScope _scope;

    private OwnedService(IServiceScope scope, T value)
    {
        _scope = scope;
        Value = value;
    }

    public T Value { get; }

    public static OwnedService<T> Create(IServiceProvider services)
    {
        var scope = services.CreateScope();
        try
        {
            return new OwnedService<T>(scope, scope.ServiceProvider.GetRequiredService<T>());
        }
        catch
        {
            // Releases whatever was created before the failure.
            scope.Dispose();
            throw;
        }
    }

    public void Dispose() => _scope.Dispose();
}
