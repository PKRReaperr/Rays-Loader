namespace RaysLoader.Services;

/// <summary>
/// Whether anybody can see the main window. While it is minimized or in the system tray, progress is
/// kept instead of shown. Changes of state are always shown.
/// </summary>
public sealed class WindowVisibility
{
    private volatile bool _isVisible = true;

    public bool IsVisible => _isVisible;

    /// <summary>The window is visible again, so what was kept has to be shown now.</summary>
    public event EventHandler? Shown;

    public void Set(bool isVisible)
    {
        if (_isVisible == isVisible) return;
        _isVisible = isVisible;
        if (isVisible) Shown?.Invoke(this, EventArgs.Empty);
    }
}
