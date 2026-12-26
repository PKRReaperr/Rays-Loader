using System.Runtime.InteropServices;

namespace RaysLoader.Tray;

/// <summary>
/// The app's icon in the system tray. Its messages arrive at the main window, which also exists
/// while it is hidden. Use it from the UI thread. The events are raised while Windows waits for
/// the window to handle a message, so a handler should only schedule its work.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 82; // WM_APP + 82
    private const nuint SubclassId = 82;
    private const uint IconId = 1;
    private const int OpenCommand = 1;
    private const int ExitCommand = 2;

    private readonly IntPtr _window;
    private readonly string _iconPath;
    private readonly string _appName;
    // Windows calls it, so it must not be collected.
    private readonly SubclassProcedure _procedure;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private IntPtr _icon;
    private string _text = string.Empty;
    private bool _wanted;
    private bool _disposed;

    public TrayIcon(IntPtr window, string iconPath, string appName)
    {
        _window = window;
        _iconPath = iconPath;
        _appName = appName;
        _procedure = HandleMessage;
        CanReceive = SetWindowSubclass(window, _procedure, SubclassId, 0);
    }

    /// <summary>Without its messages, the icon could not bring the window back.</summary>
    private bool CanReceive { get; }

    /// <summary>Windows has accepted the icon, so the window can be reached while it is hidden.</summary>
    public bool IsVisible { get; private set; }

    /// <summary>Windows is signing out or shutting down, or an installer needs the app to close.</summary>
    public bool IsSessionEnding { get; private set; }

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    /// <summary>The icon is gone, although it should be there.</summary>
    public event Action? Lost;

    public void Show(string text)
    {
        if (_disposed) return;
        _wanted = true;
        _text = text;
        if (IsVisible) Update(text);
        else Add();
    }

    public void Update(string text)
    {
        _text = text;
        if (!IsVisible) return;
        var data = CreateData();
        ShellNotifyIcon(NotifyModify, ref data);
    }

    public void Hide()
    {
        _wanted = false;
        if (!IsVisible) return;
        IsVisible = false;
        var data = CreateData();
        ShellNotifyIcon(NotifyDelete, ref data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Hide();
        _disposed = true;
        RemoveWindowSubclass(_window, _procedure, SubclassId);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _icon = IntPtr.Zero;
    }

    private void Add()
    {
        if (!CanReceive) return;
        if (_icon == IntPtr.Zero)
        {
            var dpi = GetDpiForSystem();
            _icon = LoadImage(IntPtr.Zero, _iconPath, ImageIcon, GetSystemMetricsForDpi(SmallIconWidth, dpi), GetSystemMetricsForDpi(SmallIconHeight, dpi), LoadFromFile);
            // Without a picture, the icon would be an empty space that nobody finds.
            if (_icon == IntPtr.Zero) return;
        }

        var data = CreateData();
        IsVisible = ShellNotifyIcon(NotifyAdd, ref data);
        if (!IsVisible) return;
        data.Version = NotifyIconVersion4;
        ShellNotifyIcon(NotifySetVersion, ref data);
    }

    private NotifyIconData CreateData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _window,
        Id = IconId,
        Flags = FlagMessage | FlagIcon | FlagTip | FlagShowTip,
        CallbackMessage = CallbackMessage,
        Icon = _icon,
        Tip = _text,
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    private IntPtr HandleMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message == CallbackMessage)
        {
            switch ((uint)(lParam.ToInt64() & 0xFFFF))
            {
                case IconSelected or IconKeySelected:
                    OpenRequested?.Invoke();
                    break;
                case WindowContextMenu:
                    var position = (long)wParam.ToUInt64();
                    ShowMenu((short)(position & 0xFFFF), (short)((position >> 16) & 0xFFFF));
                    break;
            }
            return IntPtr.Zero;
        }

        if (message == _taskbarCreated && _taskbarCreated != 0)
        {
            // Explorer has restarted and forgotten every icon, or only the display scaling has
            // changed. The icon still exists then, and Windows would refuse a second one.
            var wanted = _wanted;
            Hide();
            if (wanted)
            {
                _wanted = true;
                Add();
                if (!IsVisible) Lost?.Invoke();
            }
        }
        else if (message == WindowQueryEndSession) IsSessionEnding = true;
        // Something else kept Windows from ending the session.
        else if (message == WindowEndSession && wParam == UIntPtr.Zero) IsSessionEnding = false;

        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            // An ampersand would mark a shortcut key.
            AppendMenu(menu, 0, OpenCommand, $"Open {_appName}".Replace("&", "&&", StringComparison.Ordinal));
            AppendMenu(menu, MenuSeparator, 0, null);
            AppendMenu(menu, 0, ExitCommand, "Exit");
            SetMenuDefaultItem(menu, OpenCommand, 0);
            // Without this, a click elsewhere would not close the menu.
            SetForegroundWindow(_window);
            var command = TrackPopupMenuEx(menu, MenuReturnCommand | MenuRightButton, x, y, _window, IntPtr.Zero);
            if (command == OpenCommand) OpenRequested?.Invoke();
            else if (command == ExitCommand) ExitRequested?.Invoke();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private const uint NotifyAdd = 0, NotifyModify = 1, NotifyDelete = 2, NotifySetVersion = 4;
    private const uint NotifyIconVersion4 = 4;
    private const uint FlagMessage = 0x1, FlagIcon = 0x2, FlagTip = 0x4, FlagShowTip = 0x80;
    private const uint IconSelected = 0x400, IconKeySelected = 0x401;
    private const uint WindowQueryEndSession = 0x11, WindowEndSession = 0x16, WindowContextMenu = 0x7B;
    private const uint MenuSeparator = 0x800, MenuReturnCommand = 0x100, MenuRightButton = 0x2;
    private const uint ImageIcon = 1, LoadFromFile = 0x10;
    private const int SmallIconWidth = 49, SmallIconHeight = 50;

    private delegate IntPtr SubclassProcedure(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr window, SubclassProcedure procedure, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProcedure procedure, nuint id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);

    // LoadIconWithScaleDown needs version 6 of the common controls, which the app does not load.
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
