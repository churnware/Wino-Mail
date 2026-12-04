#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Serilog;
using Windows.Storage;
using Wino.Core.Domain;
using Wino.Core.Domain.Models.Authentication;

namespace Wino.Mail.WinUI.Dialogs;

/// <summary>
/// Hosts Microsoft-hosted Outlook Web Access sign-in inside an isolated WebView2 profile so organisational SSO,
/// MFA and Conditional Access complete natively. As soon as OWA issues the authenticated session cookies and
/// X-OWA-CANARY (or Bearer) token, the dialog captures them, disposes WebView2 immediately and closes.
/// </summary>
public sealed partial class OwaSignInDialog : ContentDialog
{
    private const string UserDataFolderName = "owa-signin";
    private const string DefaultOwaEntryUrl = "https://outlook.office.com/mail/";

    private const double PreferredWidth = 560;
    private const double PreferredHeight = 660;
    private const double MinimumWidth = 320;
    private const double MinimumHeight = 280;
    private const double HorizontalChrome = 96;
    private const double VerticalChrome = 240;

    private readonly string? _loginHint;
    private readonly Uri _startUri;
    private readonly DispatcherTimer _sessionPollTimer;
    private CoreWebView2? _coreWebView;
    private bool _isCompleted;
    private bool _isCapturing;
    private string? _observedCanary;
    private string? _observedBearerToken;
    private string? _observedOrigin;

    public OwaSessionCaptureResult Result { get; private set; } = OwaSessionCaptureResult.Failed();

    public OwaSignInDialog(string? loginHint, Uri? initialEndpoint = null)
    {
        _loginHint = string.IsNullOrWhiteSpace(loginHint) ? null : loginHint.Trim();
        _startUri = BuildStartUri(_loginHint, initialEndpoint);

        _sessionPollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(750)
        };
        _sessionPollTimer.Tick += SessionPollTimerTick;

        InitializeComponent();
    }

    public void Cancel() => Complete(OwaSessionCaptureResult.Canceled);

    private static Uri BuildStartUri(string? loginHint, Uri? initialEndpoint)
    {
        var baseUrl = initialEndpoint is not null && initialEndpoint.IsAbsoluteUri
            ? initialEndpoint.AbsoluteUri
            : DefaultOwaEntryUrl;

        if (string.IsNullOrWhiteSpace(loginHint))
            return new Uri(baseUrl, UriKind.Absolute);

        var separator = baseUrl.Contains('?') ? "&" : "?";
        return new Uri($"{baseUrl}{separator}login_hint={Uri.EscapeDataString(loginHint)}", UriKind.Absolute);
    }

    private async void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        if (_isCompleted)
        {
            Hide();
            return;
        }

        try
        {
            var userDataFolder = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, UserDataFolderName);
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(string.Empty, userDataFolder, new CoreWebView2EnvironmentOptions());
            await SignInWebView.EnsureCoreWebView2Async(environment);

            if (_isCompleted)
                return;

            var coreWebView = SignInWebView.CoreWebView2 ?? throw new ObjectDisposedException(nameof(SignInWebView));
            var settings = coreWebView.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.IsStatusBarEnabled = false;
            settings.IsSwipeNavigationEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
#if !DEBUG
            settings.AreDevToolsEnabled = false;
#endif

            coreWebView.NewWindowRequested += CoreNewWindowRequested;
            coreWebView.SourceChanged += CoreSourceChanged;
            coreWebView.WebResourceResponseReceived += CoreWebResourceResponseReceived;
            _coreWebView = coreWebView;

            _sessionPollTimer.Start();
            coreWebView.Navigate(_startUri.AbsoluteUri);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "The embedded OWA sign-in browser could not start.");
            Complete(OwaSessionCaptureResult.Failed(ex.Message));
        }
    }

    private void CoreNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;

        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) &&
            (target.Scheme == Uri.UriSchemeHttps || target.Scheme == Uri.UriSchemeHttp))
        {
            sender.Navigate(target.AbsoluteUri);
        }
    }

    private async void CoreWebResourceResponseReceived(CoreWebView2 sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        if (_isCompleted)
            return;

        if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var reqUri) || !IsOwaHost(reqUri.Host))
            return;

        var path = reqUri.AbsolutePath;
        bool isOwaApi = path.Contains("/owa/service.svc", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("/owa/sessiondata.ashx", StringComparison.OrdinalIgnoreCase);

        if (!isOwaApi)
            return;

        if (args.Request.Headers.Contains("X-OWA-CANARY"))
        {
            var canary = args.Request.Headers.GetHeader("X-OWA-CANARY");
            if (!string.IsNullOrWhiteSpace(canary))
            {
                _observedCanary = canary;
                _observedOrigin = $"{reqUri.Scheme}://{reqUri.Authority}";
            }
        }

        if (args.Request.Headers.Contains("Authorization"))
        {
            var auth = args.Request.Headers.GetHeader("Authorization");
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                _observedBearerToken = auth["Bearer ".Length..].Trim();
                _observedOrigin = $"{reqUri.Scheme}://{reqUri.Authority}";
            }
        }

        if (args.Response is { StatusCode: >= 200 and < 300 } &&
            (!string.IsNullOrWhiteSpace(_observedCanary) || !string.IsNullOrWhiteSpace(_observedBearerToken)))
        {
            await TryCaptureAuthenticatedSessionAsync(sender.Source);
        }
    }

    private async void SessionPollTimerTick(object? sender, object e)
    {
        if (_coreWebView is not null && !_isCompleted)
        {
            await TryCaptureAuthenticatedSessionAsync(_coreWebView.Source);
        }
    }

    private async void CoreSourceChanged(CoreWebView2 sender, CoreWebView2SourceChangedEventArgs args)
    {
        await TryCaptureAuthenticatedSessionAsync(sender.Source);
    }

    private void WebViewNavigationStarting(WebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
    }

    private async void WebViewNavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        LoadingRing.IsActive = false;
        LoadingPanel.Visibility = Visibility.Collapsed;

        if (_coreWebView is not null)
        {
            await TryCaptureAuthenticatedSessionAsync(_coreWebView.Source);
        }
    }

    private async Task TryCaptureAuthenticatedSessionAsync(string? currentUrl)
    {
        if (_isCompleted || _isCapturing || _coreWebView is null)
            return;

        if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) || !IsAuthenticatedOwaLandingUri(uri))
            return;

        _isCapturing = true;
        try
        {
            var origin = _observedOrigin ?? $"{uri.Scheme}://{uri.Authority}";

            // Query all cookies in the isolated WebView2 profile so /owa and /mail path-scoped cookies
            // (including X-OWA-CANARY) are never omitted by root-path filtering.
            var allCookies = await _coreWebView.CookieManager.GetCookiesAsync(string.Empty);

            string? canary = _observedCanary;
            var cookies = new List<OwaSessionCookie>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var c in allCookies)
            {
                if (!IsRelevantCookieDomain(c.Domain, uri.Host))
                    continue;

                var dedupKey = $"{c.Name}|{c.Domain}|{c.Path}";
                if (!seen.Add(dedupKey))
                    continue;

                if (string.Equals(c.Name, "X-OWA-CANARY", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(c.Value))
                {
                    canary ??= c.Value;
                }

                DateTimeOffset? expires = c.IsSession || c.Expires <= 0
                    ? null
                    : DateTimeOffset.FromUnixTimeSeconds((long)c.Expires);

                cookies.Add(new OwaSessionCookie(
                    c.Name,
                    c.Value,
                    c.Domain,
                    c.Path,
                    expires,
                    c.IsSecure,
                    c.IsHttpOnly));
            }

            if ((string.IsNullOrWhiteSpace(canary) && string.IsNullOrWhiteSpace(_observedBearerToken)) || cookies.Count == 0)
                return;

            StatusText.Text = Translator.OwaSignInDialog_CapturingSession;
            LoadingRing.IsActive = true;
            LoadingPanel.Visibility = Visibility.Visible;

            var session = new OwaSessionState(
                origin,
                canary ?? string.Empty,
                _loginHint ?? string.Empty,
                string.Empty,
                DateTimeOffset.UtcNow,
                cookies,
                _observedBearerToken);

            Complete(OwaSessionCaptureResult.Succeeded(session));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed while inspecting OWA session cookies.");
        }
        finally
        {
            _isCapturing = false;
        }
    }

    private static bool IsOwaHost(string host)
        => host.Equals("outlook.office.com", StringComparison.OrdinalIgnoreCase) ||
           host.Equals("outlook.office365.com", StringComparison.OrdinalIgnoreCase) ||
           host.Equals("outlook.cloud.microsoft", StringComparison.OrdinalIgnoreCase) ||
           host.EndsWith(".outlook.office.com", StringComparison.OrdinalIgnoreCase) ||
           host.EndsWith(".outlook.cloud.microsoft", StringComparison.OrdinalIgnoreCase);

    private static bool IsRelevantCookieDomain(string cookieDomain, string currentHost)
    {
        if (string.IsNullOrWhiteSpace(cookieDomain))
            return false;

        var normalized = cookieDomain.TrimStart('.');
        return currentHost.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
               currentHost.EndsWith("." + normalized, StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("office.com", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("office365.com", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("cloud.microsoft", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthenticatedOwaLandingUri(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!IsOwaHost(uri.Host))
            return false;

        var path = uri.AbsolutePath;
        if (path.StartsWith("/owa/auth", StringComparison.OrdinalIgnoreCase))
            return false;

        return path.StartsWith("/mail", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/owa", StringComparison.OrdinalIgnoreCase);
    }

    private void Complete(OwaSessionCaptureResult result)
    {
        if (_isCompleted)
            return;

        _isCompleted = true;
        _sessionPollTimer.Stop();
        Result = result;
        Hide();
    }

    private void DialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_isCompleted)
            return;

        _isCompleted = true;
        _sessionPollTimer.Stop();
        Result = OwaSessionCaptureResult.Canceled;
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _sessionPollTimer.Stop();
        _sessionPollTimer.Tick -= SessionPollTimerTick;

        if (XamlRoot is not null)
            XamlRoot.Changed -= XamlRootChanged;

        if (_coreWebView is not null)
        {
            _coreWebView.NewWindowRequested -= CoreNewWindowRequested;
            _coreWebView.SourceChanged -= CoreSourceChanged;
            _coreWebView.WebResourceResponseReceived -= CoreWebResourceResponseReceived;
            _coreWebView = null;
        }

        // Immediately dispose WebView2 so zero Chromium processes linger in memory during everyday use.
        SignInWebView.Close();
    }

    private void DialogLoaded(object sender, RoutedEventArgs e)
    {
        FitToWindow(XamlRoot);
        XamlRoot.Changed += XamlRootChanged;
    }

    private void XamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FitToWindow(sender);

    private void FitToWindow(XamlRoot? root)
    {
        if (root is null)
            return;

        SignInContent.Width = Math.Clamp(root.Size.Width - HorizontalChrome, MinimumWidth, PreferredWidth);
        SignInContent.Height = Math.Clamp(root.Size.Height - VerticalChrome, MinimumHeight, PreferredHeight);
    }
}
