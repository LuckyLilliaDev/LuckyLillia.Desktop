using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using LuckyLilliaDesktop.Utils.WebView2;

namespace LuckyLilliaDesktop.Controls;

/// <summary>导航前预置的 cookie (host-only, path=/).</summary>
public sealed record WebViewCookie(string Url, string Name, string Value, TimeSpan Lifetime);

public sealed class WebViewNavigationCompletedEventArgs(bool isSuccess, int webErrorStatus) : EventArgs
{
    public bool IsSuccess { get; } = isSuccess;
    /// <summary>平台浏览器的错误码, 仅用于日志和提示.</summary>
    public int WebErrorStatus { get; } = webErrorStatus;
}

internal interface IEmbeddedWebView
{
    string? Source { get; set; }
    bool IsClosed { get; set; }
    Func<string, WebViewCookie?>? CookieProvider { get; set; }
    event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    event EventHandler<Exception>? InitializationFailed;
    event EventHandler<string>? ThemeModeRequested;
    void Reload();
    void Shutdown();
    void SetBackgroundMode(bool hidden);
}

/// <summary>统一的内嵌浏览器入口: Windows 使用 WebView2, macOS 使用系统 WKWebView.</summary>
public sealed class WebViewHost : Decorator
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<WebViewHost, string?>(nameof(Source));
    public static readonly StyledProperty<bool> IsClosedProperty =
        AvaloniaProperty.Register<WebViewHost, bool>(nameof(IsClosed));

    private readonly IEmbeddedWebView? _browser;

    public WebViewHost()
    {
        if (OperatingSystem.IsWindows()) _browser = new WebView2Host();
        else if (OperatingSystem.IsMacOS()) _browser = new MacWebViewHost();
        if (_browser == null) return;
        _browser.NavigationCompleted += (_, args) => NavigationCompleted?.Invoke(this, args);
        _browser.InitializationFailed += (_, error) => InitializationFailed?.Invoke(this, error);
        _browser.ThemeModeRequested += (_, mode) => ThemeModeRequested?.Invoke(this, mode);
        Child = (Control)_browser;
    }

    public static bool IsSupported => OperatingSystem.IsMacOS() || WebView2Runtime.IsAvailable;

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

    public Func<string, WebViewCookie?>? CookieProvider
    {
        get => _browser?.CookieProvider;
        set { if (_browser != null) _browser.CookieProvider = value; }
    }

    public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<Exception>? InitializationFailed;
    public event EventHandler<string>? ThemeModeRequested;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_browser == null) return;
        if (change.Property == SourceProperty) _browser.Source = Source;
        else if (change.Property == IsClosedProperty) _browser.IsClosed = IsClosed;
    }

    public void Reload() => _browser?.Reload();
    public void SetBackgroundMode(bool hidden) => _browser?.SetBackgroundMode(hidden);

    public async Task ShutdownAsync()
    {
        var pid = (_browser as WebView2Host)?.BrowserProcessId;
        _browser?.Shutdown();
        if (!OperatingSystem.IsWindows()) return;
        WebView2Runtime.Shutdown();
        if (pid is int browserPid) await WebView2Runtime.WaitForBrowserExitAsync(browserPid);
    }
}
