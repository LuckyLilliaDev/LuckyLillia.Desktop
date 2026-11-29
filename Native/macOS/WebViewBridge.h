#pragma once

#ifdef __cplusplus
extern "C" {
#endif

// All functions must be called on the AppKit main thread. The returned handle is
// a retained NSView; Avalonia may attach it, but the caller still owns one retain.
// Message pointers are UTF-8 and are valid only for the duration of the callback.
// event: 1 = navigation (code 0 means success), 2 = failure, 3 = diagnostic.
typedef void (*LLWebViewCallback)(void *context, int event, int code, const char *message);

__attribute__((visibility("default"))) void *ll_webview_create(void *context, LLWebViewCallback callback);
__attribute__((visibility("default"))) void ll_webview_destroy(void *handle);
__attribute__((visibility("default"))) void ll_webview_navigate(void *handle, const char *url,
    const char *cookieName, const char *cookieValue, double expiresUnixSeconds);
__attribute__((visibility("default"))) void ll_webview_reload(void *handle);
__attribute__((visibility("default"))) void ll_webview_set_dark(void *handle, int dark);
__attribute__((visibility("default"))) void ll_webview_set_closed(void *handle, int closed);
__attribute__((visibility("default"))) void ll_webview_set_background(void *handle, int background);

#ifdef __cplusplus
}
#endif
