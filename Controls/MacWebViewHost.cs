using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Serilog;

namespace LuckyLilliaDesktop.Controls;

/// <summary>用系统 WKWebView 承载 WebUI. 原生容器的所有操作都在 Avalonia/AppKit UI 线程执行.</summary>
internal sealed partial class MacWebViewHost : NativeControlHost, IEmbeddedWebView
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<MacWebViewHost, string?>(nameof(Source));
    public static readonly StyledProperty<bool> IsClosedProperty =
        AvaloniaProperty.Register<MacWebViewHost, bool>(nameof(IsClosed));

    private nint _view;
    private GCHandle _context;
    private int _generation;
    private bool _backgroundMode;
    private bool _shutdown;

    public MacWebViewHost() => ActualThemeVariantChanged += (_, _) => ApplyTheme();

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public bool IsClosed
    {
        get => GetValue(IsClosedProperty);
        set => SetValue(IsClosedProperty, value);
    }

    public Func<string, WebViewCookie?>? CookieProvider { get; set; }
    public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<Exception>? InitializationFailed;
#pragma warning disable CS0067
    public event EventHandler<string>? ThemeModeRequested;
#pragma warning restore CS0067

    protected override unsafe IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsMacOS()) return base.CreateNativeControlCore(parent);
        ++_generation;
        try
        {
            _context = GCHandle.Alloc(this);
            _view = Native.Create(GCHandle.ToIntPtr(_context), &OnNativeEvent);
            if (_view == 0) throw new InvalidOperationException("无法创建 macOS 内嵌浏览器");
            ApplyTheme();
            Native.SetClosed(_view, IsClosed || _shutdown ? 1 : 0);
            Native.SetBackground(_view, _backgroundMode ? 1 : 0);
            NavigateToSource();
            // Avalonia owns placement and sizing. The bridge keeps its own retain
            // until DestroyNativeControlCore and resizes WKWebView with its NSView.
            return new PlatformHandle(_view, "NSView");
        }
        catch (Exception ex)
        {
            ReleaseNativeView();
            var generation = _generation;
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _generation && !_shutdown) ReportFailure(ex);
            });
            return base.CreateNativeControlCore(parent);
        }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (_view != 0 && control.Handle == _view) ReleaseNativeView();
        else base.DestroyNativeControlCore(control);
    }

    private void ReleaseNativeView()
    {
        ++_generation;
        var view = _view;
        _view = 0;
        // The native destroy function clears callbacks and pending navigations
        // before we release the managed context used by those callbacks.
        try { if (view != 0) Native.Destroy(view); }
        finally { if (_context.IsAllocated) _context.Free(); }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty) NavigateToSource();
        else if (change.Property == IsClosedProperty && _view != 0 && !_shutdown)
        {
            // Refresh the cookie while the browser is still closed, then reopen
            // with the current WebUI password and port.
            if (!IsClosed) NavigateToSource();
            Native.SetClosed(_view, IsClosed ? 1 : 0);
        }
    }

    private void NavigateToSource()
    {
        if (_view == 0 || _shutdown) return;
        var source = Source;
        WebViewCookie? cookie = null;
        if (!string.IsNullOrWhiteSpace(source))
        {
            try { cookie = CookieProvider?.Invoke(source); }
            catch (Exception ex) { Log.Warning(ex, "WKWebView 取导航前 cookie 失败"); }
        }
        Native.Navigate(_view, source, cookie?.Name, cookie?.Value,
            cookie == null ? 0 : DateTimeOffset.UtcNow.Add(cookie.Lifetime).ToUnixTimeSeconds());
    }

    private void ApplyTheme()
    {
        if (_view != 0 && !_shutdown)
            Native.SetDark(_view, ActualThemeVariant == ThemeVariant.Dark ? 1 : 0);
    }

    public void Reload()
    {
        if (_view != 0 && !_shutdown && !IsClosed) Native.Reload(_view);
    }

    public void SetBackgroundMode(bool hidden)
    {
        _backgroundMode = hidden;
        if (_view != 0 && !_shutdown) Native.SetBackground(_view, hidden ? 1 : 0);
    }

    public void Shutdown()
    {
        _shutdown = true;
        if (_view == 0) return;
        Native.SetClosed(_view, 1);
        Native.Navigate(_view, null, null, null, 0);
    }

    private void ReportFailure(Exception error)
    {
        Log.Error(error, "WKWebView 初始化失败");
        if (_view != 0) Native.SetClosed(_view, 1);
        InitializationFailed?.Invoke(this, error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeEvent(nint context, int kind, int code, nint message)
    {
        try
        {
            if (context == 0 || GCHandle.FromIntPtr(context).Target is not MacWebViewHost host) return;
            // The UTF-8 pointer belongs to the native callback stack. Copy it
            // before returning; queued UI events must never keep that pointer.
            var text = Marshal.PtrToStringUTF8(message) ?? "WKWebView";
            var generation = host._generation;
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != host._generation || host._shutdown) return;
                if (kind == 1)
                {
                    Log.Information("WKWebView 导航完成: success={Success}, status={Status}", code == 0, code);
                    host.NavigationCompleted?.Invoke(host, new WebViewNavigationCompletedEventArgs(code == 0, code));
                }
                else if (kind == 2) host.ReportFailure(new InvalidOperationException(text));
                else if (code != 0) Log.Warning("{WebViewMessage}", text);
                else Log.Information("{WebViewMessage}", text);
            });
        }
        catch (Exception ex)
        {
            // Managed exceptions must never cross the native callback boundary.
            Log.Error(ex, "处理 WKWebView 回调失败");
        }
    }

    private static partial class Native
    {
        private const string Library = "LuckyLilliaWebView";

        [LibraryImport(Library, EntryPoint = "ll_webview_create")]
        internal static unsafe partial nint Create(nint context, delegate* unmanaged[Cdecl]<nint, int, int, nint, void> callback);
        [LibraryImport(Library, EntryPoint = "ll_webview_destroy")]
        internal static partial void Destroy(nint view);
        [LibraryImport(Library, EntryPoint = "ll_webview_navigate", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial void Navigate(nint view, string? url, string? cookieName, string? cookieValue, double expiresUnixSeconds);
        [LibraryImport(Library, EntryPoint = "ll_webview_reload")]
        internal static partial void Reload(nint view);
        [LibraryImport(Library, EntryPoint = "ll_webview_set_dark")]
        internal static partial void SetDark(nint view, int dark);
        [LibraryImport(Library, EntryPoint = "ll_webview_set_closed")]
        internal static partial void SetClosed(nint view, int closed);
        [LibraryImport(Library, EntryPoint = "ll_webview_set_background")]
        internal static partial void SetBackground(nint view, int background);
    }
}
