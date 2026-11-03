using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using OpenSage.Input;
using OpenSage.Mathematics;
using OpenSage.Utilities;
using Veldrid;
using Veldrid.Sdl2;
using Veldrid.StartupUtilities;
using Rectangle = OpenSage.Mathematics.Rectangle;

namespace OpenSage;

public sealed class GameWindow : DisposableBase
{
    public event EventHandler ClientSizeChanged;

    private readonly Sdl2Window _window;

    private bool _closing;
    private int _lastMouseX;
    private int _lastMouseY;
    private WindowState _stateBeforeFullscreen = WindowState.Normal;
    private Rectangle _lastNormalBounds;

    private void RaiseClientSizeChanged()
    {
        ClientSizeChanged?.Invoke(this, EventArgs.Empty);
    }

    public Swapchain Swapchain { get; private set; }

    public Rectangle ClientBounds
    {
        get
        {
            var result = _window.Bounds;
            return new Rectangle(0, 0, result.Width, result.Height);
        }
    }

    public bool HasFocus => _window.Focused;
    public System.Numerics.Vector2 MouseDelta => _window.MouseDelta;

    public bool IsCursorVisible
    {
        get => _window.CursorVisible;
        set => _window.CursorVisible = value;
    }

    public float WindowScale { get; private set; }

    public InputSnapshot CurrentInputSnapshot { get; private set; }

    public Queue<InputMessage> MessageQueue { get; } = new Queue<InputMessage>();

    public bool Fullscreen
    {
        get => _window.WindowState == WindowState.BorderlessFullScreen;
        set => _window.WindowState = value ? WindowState.BorderlessFullScreen : WindowState.Normal;
    }

    public bool Maximized
    {
        get { return _window.WindowState == WindowState.Maximized; }
        set { _window.WindowState = value ? WindowState.Maximized : WindowState.Normal; }
    }

    /// <summary>Window bounds in screen coordinates (position + size).</summary>
    public Rectangle WindowBounds => new(
        _window.Bounds.X,
        _window.Bounds.Y,
        _window.Bounds.Width,
        _window.Bounds.Height);

    /// <summary>Sets position and size of the (normal-state) window.</summary>
    public void SetWindowBounds(int x, int y, int width, int height)
    {
        _window.X = x;
        _window.Y = y;
        _window.Width = width;
        _window.Height = height;
        _lastNormalBounds = WindowBounds;
    }

    /// <summary>
    /// Toggles between borderless fullscreen and the previous windowed state
    /// (normal or maximized), like the Alt+Enter behaviour of classic Win32 games.
    /// </summary>
    public void ToggleFullscreen()
    {
        if (_window.WindowState == WindowState.BorderlessFullScreen)
        {
            // Выходить из fullscreen можно только через Normal: SDL игнорирует
            // Maximize/Restore для полноэкранного окна (Alt+Enter из maximized
            // навсегда залипал в fullscreen). Normal снимает fullscreen, затем
            // восстанавливаем прежнее состояние/геометрию — SDL сам не вернёт
            // прежний размер окна.
            _window.WindowState = WindowState.Normal;
            if (_stateBeforeFullscreen == WindowState.Maximized)
            {
                _window.WindowState = WindowState.Maximized;
            }
            else
            {
                SetWindowBounds(_lastNormalBounds);
            }
        }
        else
        {
            _stateBeforeFullscreen = _window.WindowState == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
            _window.WindowState = WindowState.BorderlessFullScreen;
        }
    }

    /// <summary>
    /// Restores the window state saved by a previous session (normal with
    /// bounds, maximized, or fullscreen). Call right after construction,
    /// before the graphics device is created. Missing/corrupt file: no-op.
    /// </summary>
    public void ApplySavedState(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            string state = null;
            int x = 0, y = 0, w = 0, h = 0;
            foreach (var raw in File.ReadAllLines(filePath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                {
                    continue;
                }
                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();
                switch (key)
                {
                    case "state":
                        state = val.ToLowerInvariant();
                        break;
                    case "x":
                        int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out x);
                        break;
                    case "y":
                        int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
                        break;
                    case "w":
                        int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out w);
                        break;
                    case "h":
                        int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out h);
                        break;
                }
            }

            if (state == "fullscreen")
            {
                _stateBeforeFullscreen = WindowState.Normal;
                _window.WindowState = WindowState.BorderlessFullScreen;
            }
            else if (state == "maximized")
            {
                _window.WindowState = WindowState.Maximized;
            }
            else if (state == "normal" && w > 0 && h > 0)
            {
                SetWindowBounds(ClampedBounds(x, y, w, h));
            }
        }
        catch
        {
            // Unreadable state file - keep the default window.
        }
    }

    /// <summary>Saves the current window state (mode + last normal bounds) for the next session.</summary>
    public void SaveState(string filePath)
    {
        try
        {
            var bounds = _window.WindowState == WindowState.Normal
                ? WindowBounds
                : _lastNormalBounds;
            var state = _window.WindowState == WindowState.BorderlessFullScreen
                ? "fullscreen"
                : _window.WindowState == WindowState.Maximized
                    ? "maximized"
                    : "normal";
            File.WriteAllText(filePath,
                "# window state saved on exit\n" +
                $"state = {state}\n" +
                $"x = {bounds.X}\n" +
                $"y = {bounds.Y}\n" +
                $"w = {bounds.Width}\n" +
                $"h = {bounds.Height}\n");
        }
        catch
        {
            // Not fatal if the state cannot be written.
        }
    }

    // Keeps the window reachable after a display-mode change between sessions.
    private Rectangle ClampedBounds(int x, int y, int width, int height)
    {
        if (Sdl2Interop.TryGetDisplayUsableBounds(0, out var usable))
        {
            width = Math.Min(width, usable.W);
            height = Math.Min(height, usable.H);
            x = Math.Clamp(x, usable.X, usable.X + usable.W - Math.Min(120, width));
            y = Math.Clamp(y, usable.Y, usable.Y + usable.H - Math.Min(60, height));
        }
        return new Rectangle(x, y, width, height);
    }

    /// <summary>
    /// Usable (taskbar-excluded) size of the primary display; false if SDL
    /// cannot tell. Used by graphics settings to filter resolution presets.
    /// </summary>
    public static bool TryGetPrimaryDisplaySize(out int width, out int height)
    {
        if (Sdl2Interop.TryGetDisplayUsableBounds(0, out var usable))
        {
            width = usable.W;
            height = usable.H;
            return true;
        }
        width = 0;
        height = 0;
        return false;
    }

    /// <summary>
    /// Switches to the normal (windowed) state with the given client size,
    /// centered on the primary display — the graphics menu "window
    /// resolution" action. Fullscreen/maximized is left first so the bounds
    /// actually apply; the swapchain follows via HandleResized.
    /// </summary>
    public void CenterWindowed(int width, int height)
    {
        if (_window.WindowState != WindowState.Normal)
        {
            _window.WindowState = WindowState.Normal;
        }
        Rectangle bounds;
        if (Sdl2Interop.TryGetDisplayUsableBounds(0, out var usable))
        {
            bounds = ClampedBounds(
                usable.X + (usable.W - width) / 2,
                usable.Y + (usable.H - height) / 2,
                width, height);
        }
        else
        {
            bounds = new Rectangle(80, 60, width, height);
        }
        SetWindowBounds(bounds);
    }

    private void SetWindowBounds(Rectangle bounds) => SetWindowBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);

    public GameWindow(string title, int x, int y, int width, int height, bool fullscreen)
    {
        var windowState = fullscreen ? WindowState.BorderlessFullScreen : WindowState.Normal;

        // Get display scale for primary monitor.
        // TODO: Track moving window to a different display,
        // which may change the scale.
        WindowScale = Sdl2Interop.GetDisplayScale(0);

        var windowCreateInfo = new WindowCreateInfo(
            (int)(WindowScale * x),
            (int)(WindowScale * y),
            (int)(WindowScale * width),
            (int)(WindowScale * height),
            windowState,
            title);

        _window = VeldridStartup.CreateWindow(ref windowCreateInfo);
        _lastNormalBounds = WindowBounds;

        _window.KeyDown += HandleKeyDown;
        _window.KeyUp += HandleKeyUp;

        _window.MouseDown += HandleMouseDown;
        _window.MouseUp += HandleMouseUp;
        _window.MouseMove += HandleMouseMove;
        _window.MouseWheel += HandleMouseWheel;

        _window.Resized += HandleResized;

        _window.Closing += HandleClosing;
    }

    public GraphicsDevice CreateGraphicsDevice(GraphicsDeviceOptions options, GraphicsBackend backend)
    {
        var graphicsDevice = VeldridStartup.CreateGraphicsDevice(_window, options, backend);
        Swapchain = graphicsDevice.MainSwapchain;
        return graphicsDevice;
    }

    private void HandleClosing()
    {
        _closing = true;
    }

    private void HandleResized()
    {
        if (_window.WindowState == WindowState.Normal)
        {
            _lastNormalBounds = WindowBounds;
        }

        Swapchain.Resize(
            (uint)_window.Bounds.Width,
            (uint)_window.Bounds.Height);

        RaiseClientSizeChanged();
    }

    private void HandleKeyDown(KeyEvent evt)
    {
        var message = InputMessage.CreateKeyDown(evt.Key, evt.Modifiers);
        MessageQueue.Enqueue(message);
    }

    private void HandleKeyUp(KeyEvent evt)
    {
        var message = InputMessage.CreateKeyUp(evt.Key, evt.Modifiers);
        MessageQueue.Enqueue(message);
    }

    private void HandleMouseDown(MouseEvent evt)
    {
        InputMessageType? getMessageType()
        {
            switch (evt.MouseButton)
            {
                case MouseButton.Left:
                    return InputMessageType.MouseLeftButtonDown;
                case MouseButton.Middle:
                    return InputMessageType.MouseMiddleButtonDown;
                case MouseButton.Right:
                    return InputMessageType.MouseRightButtonDown;
                default:
                    return null;
            }
        }

        var messageType = getMessageType();
        if (messageType == null)
        {
            return;
        }

        var message = InputMessage.CreateMouseButton(messageType.Value, new Point2D(_lastMouseX, _lastMouseY));
        MessageQueue.Enqueue(message);
    }

    private void HandleMouseUp(MouseEvent evt)
    {
        InputMessageType? getMessageType()
        {
            switch (evt.MouseButton)
            {
                case MouseButton.Left:
                    return InputMessageType.MouseLeftButtonUp;
                case MouseButton.Middle:
                    return InputMessageType.MouseMiddleButtonUp;
                case MouseButton.Right:
                    return InputMessageType.MouseRightButtonUp;
                default:
                    return null;
            }
        }

        var messageType = getMessageType();
        if (messageType == null)
        {
            return;
        }

        var message = InputMessage.CreateMouseButton(messageType.Value, new Point2D(_lastMouseX, _lastMouseY));
        MessageQueue.Enqueue(message);
    }

    private void HandleMouseMove(MouseMoveEventArgs args)
    {
        _lastMouseX = args.State.X;
        _lastMouseY = args.State.Y;

        var message = InputMessage.CreateMouseMove(new Point2D(args.State.X, args.State.Y));
        MessageQueue.Enqueue(message);
    }

    private void HandleMouseWheel(MouseWheelEventArgs args)
    {
        var message = InputMessage.CreateMouseWheel((int)args.WheelDelta);
        MessageQueue.Enqueue(message);
    }

    public void Close()
    {
        _closing = true;
    }

    public bool PumpEvents()
    {
        CurrentInputSnapshot = _window.PumpEvents();

        if (_closing)
        {
            return false;
        }

        return true;
    }

    protected override void Dispose(bool disposeManagedResources)
    {
        // TODO: This isn't right.
        _window.Close();

        base.Dispose(disposeManagedResources);
    }
}
