#import "WebViewBridge.h"
#import <AppKit/AppKit.h>
#import <WebKit/WebKit.h>

static NSString *const LLThemeFollowScript =
    @"(() => { try { const key = 'llbot-theme'; let obj = null;"
     "try { obj = JSON.parse(localStorage.getItem(key) || 'null'); } catch {}"
     "if (!obj || typeof obj !== 'object') obj = { state: {}, version: 0 };"
     "obj.state = Object.assign({}, obj.state, { mode: 'auto' });"
     "localStorage.setItem(key, JSON.stringify(obj)); } catch {} })();";

@interface LLWebViewHost : NSView <WKNavigationDelegate, WKUIDelegate>
@property(nonatomic, assign) void *context;
@property(nonatomic, assign) LLWebViewCallback callback;
@property(nonatomic, strong) WKWebView *webView;
@property(nonatomic, strong) WKNavigation *navigation;
@property(nonatomic, copy) NSString *source;
@property(nonatomic, copy) NSString *cookieName;
@property(nonatomic, copy) NSString *cookieValue;
@property(nonatomic, assign) double cookieExpiry;
@property(nonatomic, assign) NSUInteger generation;
@property(nonatomic, assign) BOOL closed;
@property(nonatomic, assign) BOOL disposed;
@property(nonatomic, assign) BOOL dark;
@property(nonatomic, assign) BOOL background;
- (void)emit:(int)event code:(int)code message:(NSString *)message;
- (void)reportException:(NSException *)exception;
- (void)openWebView;
- (void)closeWebView;
- (void)navigateToSource;
- (void)applyAppearance;
- (void)applyBackground;
@end

@implementation LLWebViewHost

- (BOOL)isFlipped { return YES; }

- (void)emit:(int)event code:(int)code message:(NSString *)message
{
    if (!self.disposed && self.callback != NULL)
        self.callback(self.context, event, code, message.UTF8String);
}

- (void)reportException:(NSException *)exception
{
    // An exception's reason can contain request data, so only expose its type.
    [self emit:2 code:-1 message:[NSString stringWithFormat:@"WKWebView exception: %@", exception.name]];
}

- (void)openWebView
{
    if (self.disposed || self.closed || self.webView != nil) return;
    WKWebViewConfiguration *configuration = [[WKWebViewConfiguration alloc] init];
    configuration.websiteDataStore = WKWebsiteDataStore.defaultDataStore;
    WKUserScript *script = [[WKUserScript alloc] initWithSource:LLThemeFollowScript
        injectionTime:WKUserScriptInjectionTimeAtDocumentStart forMainFrameOnly:YES];
    [configuration.userContentController addUserScript:script];
    WKWebView *webView = [[WKWebView alloc] initWithFrame:self.bounds configuration:configuration];
    self.webView = webView;
    webView.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
    webView.navigationDelegate = self;
    webView.UIDelegate = self;
    [self addSubview:webView];
    [self applyAppearance];
    [self applyBackground];
    [self emit:3 code:0 message:@"WKWebView 已创建"];
    [self navigateToSource];
}

- (void)closeWebView
{
    ++self.generation;
    WKWebView *webView = self.webView;
    self.webView = nil;
    self.navigation = nil;
    // Delegate properties are weak. Detach them before cancelling any requests,
    // including when the managed callback context is about to be released.
    webView.navigationDelegate = nil;
    webView.UIDelegate = nil;
    [webView stopLoading];
    [webView removeFromSuperview];
}

- (void)loadRequest:(NSURLRequest *)request webView:(WKWebView *)webView generation:(NSUInteger)generation
{
    if (self.disposed || self.closed || generation != self.generation || self.webView != webView) return;
    @try {
        self.navigation = [webView loadRequest:request];
        [self emit:3 code:0 message:@"WKWebView 开始导航"];
    } @catch (NSException *exception) {
        [self reportException:exception];
    }
}

- (void)navigateToSource
{
    WKWebView *webView = self.webView;
    if (self.disposed || self.closed || webView == nil || self.source.length == 0) return;
    NSUInteger generation = ++self.generation;
    NSURL *url = [NSURL URLWithString:self.source];
    NSString *scheme = url.scheme.lowercaseString;
    if (url.host.length == 0 || (![@"http" isEqualToString:scheme] && ![@"https" isEqualToString:scheme])) {
        [self emit:1 code:(int)NSURLErrorBadURL message:@"WKWebView 无法加载此地址"];
        return;
    }
    NSURLRequest *request = [NSURLRequest requestWithURL:url];
    if (self.cookieName.length == 0 || self.cookieValue == nil) {
        [self loadRequest:request webView:webView generation:generation];
        return;
    }
    // OriginURL creates a host-only cookie. Do not use a leading-dot domain: all
    // LLBot instances share a host, while their cookie names identify the port.
    NSMutableDictionary *properties = [@{
        NSHTTPCookieName: self.cookieName,
        NSHTTPCookieValue: self.cookieValue,
        NSHTTPCookieOriginURL: url,
        NSHTTPCookiePath: @"/",
        NSHTTPCookieExpires: [NSDate dateWithTimeIntervalSince1970:self.cookieExpiry],
    } mutableCopy];
    if ([@"https" isEqualToString:scheme]) properties[NSHTTPCookieSecure] = @"TRUE";
    NSHTTPCookie *cookie = [NSHTTPCookie cookieWithProperties:properties];
    if (cookie == nil) {
        [self emit:3 code:-1 message:@"WKWebView 无法预置登录 cookie，继续加载页面"];
        [self loadRequest:request webView:webView generation:generation];
        return;
    }
    __weak LLWebViewHost *weakHost = self;
    __weak WKWebView *weakWebView = webView;
    [webView.configuration.websiteDataStore.httpCookieStore setCookie:cookie completionHandler:^{
        // Make the main-thread requirement explicit even if the implementation
        // of WKHTTPCookieStore changes its completion queue.
        dispatch_async(dispatch_get_main_queue(), ^{
            LLWebViewHost *host = weakHost;
            WKWebView *currentView = weakWebView;
            if (host == nil || currentView == nil) return;
            [host loadRequest:request webView:currentView generation:generation];
        });
    }];
}

- (void)applyAppearance
{
    NSAppearance *appearance = [NSAppearance appearanceNamed:self.dark ? NSAppearanceNameDarkAqua : NSAppearanceNameAqua];
    self.appearance = appearance;
    self.webView.appearance = appearance;
    if (@available(macOS 12.0, *)) {
        self.webView.underPageBackgroundColor = self.dark ?
            [NSColor colorWithWhite:0.10 alpha:1.0] : [NSColor colorWithWhite:0.99 alpha:1.0];
    }
}

- (void)applyBackground
{
    self.webView.hidden = self.background;
    // WebKit manages inactive rendering itself. This is not JavaScript suspension.
    if (@available(macOS 12.0, *))
        [self.webView setAllMediaPlaybackSuspended:self.background completionHandler:nil];
}

- (void)webView:(WKWebView *)webView didStartProvisionalNavigation:(WKNavigation *)navigation
{
    if (!self.disposed && webView == self.webView) self.navigation = navigation;
}

- (void)webView:(WKWebView *)webView didFinishNavigation:(WKNavigation *)navigation
{
    if (!self.disposed && webView == self.webView && navigation == self.navigation)
        [self emit:1 code:0 message:@"WKWebView 导航完成"];
}

- (void)reportNavigationError:(NSError *)error webView:(WKWebView *)webView navigation:(WKNavigation *)navigation
{
    if (self.disposed || webView != self.webView || navigation != self.navigation) return;
    // Cancelling a load during reload, navigation or shutdown is expected.
    if ([error.domain isEqualToString:NSURLErrorDomain] && error.code == NSURLErrorCancelled) return;
    [self emit:1 code:(int)error.code message:[NSString stringWithFormat:@"WKWebView 导航失败 (%@, %ld)",
        error.domain, (long)error.code]];
}

- (void)webView:(WKWebView *)webView didFailProvisionalNavigation:(WKNavigation *)navigation withError:(NSError *)error
{
    [self reportNavigationError:error webView:webView navigation:navigation];
}

- (void)webView:(WKWebView *)webView didFailNavigation:(WKNavigation *)navigation withError:(NSError *)error
{
    [self reportNavigationError:error webView:webView navigation:navigation];
}

- (void)webViewWebContentProcessDidTerminate:(WKWebView *)webView
{
    if (!self.disposed && webView == self.webView)
        [self emit:2 code:-1 message:@"WKWebView 页面进程已退出"];
}

- (WKWebView *)webView:(WKWebView *)webView createWebViewWithConfiguration:(WKWebViewConfiguration *)configuration
    forNavigationAction:(WKNavigationAction *)navigationAction windowFeatures:(WKWindowFeatures *)windowFeatures
{
    if (self.disposed || webView != self.webView) return nil;
    NSURL *url = navigationAction.request.URL;
    NSString *scheme = url.scheme.lowercaseString;
    if ([@"http" isEqualToString:scheme] || [@"https" isEqualToString:scheme]) {
        @try { [NSWorkspace.sharedWorkspace openURL:url]; }
        @catch (NSException *exception) { [self emit:3 code:-1 message:@"WKWebView 无法打开外部链接"]; }
    }
    return nil;
}

@end

// AppKit views and this bridge are main-thread-only. No managed context is
// retained by completion blocks: they weakly reference the native host instead.
static void LLPerform(void *handle, void (^action)(LLWebViewHost *host))
{
    if (handle == NULL) return;
    LLWebViewHost *host = (__bridge LLWebViewHost *)handle;
    if (host.disposed) return;
    @try { action(host); }
    @catch (NSException *exception) { [host reportException:exception]; }
}

void *ll_webview_create(void *context, LLWebViewCallback callback)
{
    @autoreleasepool {
        LLWebViewHost *host = nil;
        @try {
            host = [[LLWebViewHost alloc] initWithFrame:NSMakeRect(0, 0, 1, 1)];
            host.context = context;
            host.callback = callback;
            [host openWebView];
            return (__bridge_retained void *)host;
        } @catch (NSException *exception) {
            if (host != nil) {
                [host reportException:exception];
                host.callback = NULL;
                host.context = NULL;
                host.disposed = YES;
                @try { [host closeWebView]; } @catch (NSException *ignored) {}
            } else if (callback != NULL) {
                callback(context, 2, -1, "WKWebView container creation failed");
            }
            return NULL;
        }
    }
}

void ll_webview_destroy(void *handle)
{
    if (handle == NULL) return;
    @autoreleasepool {
        LLWebViewHost *host = (__bridge_transfer LLWebViewHost *)handle;
        // Disable callbacks before any operation that could invoke a delegate.
        host.disposed = YES;
        host.callback = NULL;
        host.context = NULL;
        @try { [host closeWebView]; } @catch (NSException *ignored) {}
        @try { [host removeFromSuperview]; } @catch (NSException *ignored) {}
    }
}

void ll_webview_navigate(void *handle, const char *url, const char *cookieName, const char *cookieValue, double expiresUnixSeconds)
{
    LLPerform(handle, ^(LLWebViewHost *host) {
        host.source = url == NULL ? nil : [NSString stringWithUTF8String:url];
        host.cookieName = cookieName == NULL ? nil : [NSString stringWithUTF8String:cookieName];
        host.cookieValue = cookieValue == NULL ? nil : [NSString stringWithUTF8String:cookieValue];
        host.cookieExpiry = expiresUnixSeconds;
        // Also invalidate a pending cookie callback when the source is cleared.
        ++host.generation;
        [host navigateToSource];
    });
}

void ll_webview_reload(void *handle)
{
    LLPerform(handle, ^(LLWebViewHost *host) {
        if (host.closed || host.webView == nil) return;
        ++host.generation;
        if (host.webView.URL != nil) host.navigation = [host.webView reload];
        else [host navigateToSource];
    });
}

void ll_webview_set_dark(void *handle, int dark)
{
    LLPerform(handle, ^(LLWebViewHost *host) {
        host.dark = dark != 0;
        [host applyAppearance];
    });
}

void ll_webview_set_closed(void *handle, int closed)
{
    LLPerform(handle, ^(LLWebViewHost *host) {
        host.closed = closed != 0;
        if (host.closed) [host closeWebView];
        else [host openWebView];
    });
}

void ll_webview_set_background(void *handle, int background)
{
    LLPerform(handle, ^(LLWebViewHost *host) {
        host.background = background != 0;
        [host applyBackground];
    });
}
