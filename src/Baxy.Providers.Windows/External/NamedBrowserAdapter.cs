using System.Text.Json;

namespace Baxy.Providers.Windows.External;

internal sealed class NamedBrowserAdapter : IExternalOperationAdapter, IDisposable
{
    private readonly string _dataRoot;
    private readonly CdpBrowserSessionContext? _sessionContext;
    private readonly UserBrowserSurface? _userBrowser;
    private readonly Dictionary<string, CdpBrowserSession> _browsers = new(StringComparer.Ordinal);

    internal NamedBrowserAdapter(string dataRoot, CdpBrowserSessionContext? sessionContext)
        : this(dataRoot, sessionContext, opera: null,
            userBrowser: new UserBrowserSurface(new WindowsUserBrowserPlatform()))
    {
    }

    internal NamedBrowserAdapter(
        string dataRoot,
        CdpBrowserSessionContext? sessionContext,
        CdpBrowserSession? opera = null,
        UserBrowserSurface? userBrowser = null)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _sessionContext = sessionContext;
        _userBrowser = userBrowser;
        if (opera is not null)
            _browsers.Add("opera", opera);
    }

    public bool CanHandle(string operation) => operation == "browser.navigate.named";

    public async ValueTask<ExternalCapabilityReceipt> InvokeAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var effectBoundary = new ExternalEffectBoundary();
        string browser;
        try
        {
            browser = ExternalJson.RequiredString(arguments, "browser");
        }
        catch (InvalidDataException)
        {
            return ExternalJson.FailureBeforeEffect(operation, "named_browser_invalid");
        }
        if (browser is not ("opera" or "opera_gx" or "chrome" or "edge" or "brave"))
            return ExternalJson.Failure(operation, "named_browser_invalid");
        // WEB1739: error codes and the post-read authority name the browser family
        // («chrome_not_installed», «edge_cdp_url_postread»), never Opera for another browser.
        string family = browser is "opera" or "opera_gx" ? "opera" : browser;
        // Ronda q-web: the address is held to browser.navigate's rule (RequireWebUri) before anything opens, in the
        // person's browser or by CDP; https://bank@evil.example/ was opened in both.
        Uri target;
        try
        {
            target = WebBrowserAdapter.RequireWebUri(
                WebBrowserAdapter.WithWebScheme(ExternalJson.RequiredString(arguments, "url")));
        }
        catch (InvalidDataException)
        {
            return ExternalJson.FailureBeforeEffect(operation, "named_browser_url_invalid");
        }
        // The browser the model named is the one used: «opera» is Opera, «opera_gx» is Opera GX, and an absent one
        // fails as not installed (BAXY Renew audit 2026-10-15; it was Opera GX in place of Opera, WEB1797).
        // M122 (owner 2026-10-02): the browser named is the person's own default
        // one, so the page opens there, in their profile and signed-in sessions,
        // not in a private profile of the same browser.
        if (!_browsers.ContainsKey(browser)
            && _userBrowser?.Resolve() is { } userBrowser
            && string.Equals(userBrowser.Family, browser, StringComparison.Ordinal))
        {
            ExternalCapabilityReceipt? opened;
            try
            {
                opened = await _userBrowser.NavigateAsync(
                    operation, userBrowser, target, effectBoundary, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested && effectBoundary.WasCrossed)
            {
                return effectBoundary.Failure(operation, UserBrowserSurface.NavigationUnconfirmed);
            }
            if (opened is not null)
            {
                _sessionContext?.UseUserBrowser(userBrowser);
                return opened;
            }
        }
        if (!_browsers.TryGetValue(browser, out CdpBrowserSession? session))
        {
            string? executable = ResolveBrowser(browser);
            if (executable is null)
                // Ronda final: only the usual install folders are read; not there is not «not installed».
                return ExternalJson.Failure(operation, family + "_not_found_in_known_locations");
            // La sesion de un navegador con nombre tambien es del equipo, no del
            // turno: vive donde la del navegador por defecto y sobrevive igual.
            session = new CdpBrowserSession(
                WebBrowserAdapter.SharedBrowserProfile(_dataRoot, browser), executable);
            _browsers.Add(browser, session);
        }
        // NAV2 (RVQ21, aviso 6): the session becomes the active one only when the navigation arrives (below); one that
        // fails with no page opened leaves the active one as it was (NAV3: one that opened a page, Failed below).
        CdpNavigationResult navigation;
        try
        {
            effectBoundary.Cross(cancellationToken);
            navigation = await session.NavigateAsync(target, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested && effectBoundary.WasCrossed)
        {
            return effectBoundary.Failure(operation, family + "_cdp_unavailable");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return effectBoundary.Failure(operation, family + "_cdp_timeout");
        }
        catch (CdpCommandException exception)
        {
            return effectBoundary.Failure(operation, exception.Code);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException
            or TimeoutException)
        {
            return effectBoundary.Failure(operation, family + "_cdp_unavailable");
        }
        if (!navigation.Verified)
            return Failed(navigation.ErrorCode);
        string? executablePath = session.ObservedExecutablePath;
        if (executablePath is null)
            return Failed("named_browser_identity_not_verified");
        // NAV1: the site's own block page for automated requests is no arrival at what was asked.
        // NAV3 (RVS45, B1): what a later navigation with no browser is held to is the address asked of it, not the page the
        // site put in front: that address asked again goes to the person's default browser.
        if (Uri.TryCreate(navigation.FinalUrl, UriKind.Absolute, out Uri? blocked) && UserBrowserSurface.IsBlockPage(target, blocked))
        {
            _sessionContext?.Activate(session, target);
            return UserBrowserSurface.BlockedPage(operation, browser, family, target, blocked,
                DefaultToTell(browser, _userBrowser?.Resolve()));
        }
        if (!Uri.TryCreate(navigation.FinalUrl, UriKind.Absolute, out Uri? final)
            || !DestinationMatches(target, final))
            return Failed("named_browser_destination_not_verified");
        // NAV2 (aviso 3): the page it arrived at is what a later navigation with no browser is held to; NAV3 (B1): by the
        // address asked, which a page that adds parameters of its own no longer hides.
        _sessionContext?.Activate(session, target);
        return ExternalJson.Success(operation, ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("browser", browser);
            writer.WriteString("executablePath", executablePath);
            writer.WriteString("finalUrl", navigation.FinalUrl);
            writer.WriteString("targetId", navigation.TargetId);
            writer.WriteString("authority", family + "_cdp_url_postread");
            writer.WriteEndObject();
        }), navigation.EffectObserved);

        // NAV3 (RVS45, B2: a failure that had opened a page —a consent page in front of the site— left the reads on the
        // browser before, the person's own: E016 again): the page it shows is what is read next, and no page is kept for
        // a later navigation with no browser.
        ExternalCapabilityReceipt Failed(string code)
        {
            if (navigation.EffectObserved)
                _sessionContext?.Activate(session);
            return effectBoundary.Failure(operation, code, navigation.EffectObserved);
        }
    }

    public void Dispose()
    {
        foreach (CdpBrowserSession session in _browsers.Values)
        {
            _sessionContext?.Deactivate(session);
            session.Dispose();
        }
        _browsers.Clear();
    }

    // NAV4 (b1): the default browser a block receipt of the browser asked for tells, when it is another one. NAV4B
    // (RVQ32): the browser asked for, not its family: Opera GX asked with Opera GX the default one would be told «it is
    // Opera GX, not opera», of the browser the block page had just opened in.
    internal static string? DefaultToTell(string browser, UserBrowserIdentity? person) =>
        person is not null && person.Family != browser ? person.DisplayName : null;

    internal static bool DestinationMatches(Uri requested, Uri observed)
    {
        if (string.Equals(requested.AbsoluteUri, observed.AbsoluteUri, StringComparison.Ordinal))
            return true;
        // WEB1745 «abre youtube.com en Chrome»: a site answers on its canonical host
        // (youtube.com → www.youtube.com/). Same scheme, the same host modulo a
        // leading "www.", no user info and the same path is the same destination;
        // any other host or path (a login page, a redirect elsewhere) is not.
        // Renew al máximo (w8): nor is the same path with another query (youtube.com/watch?v=A that ended on ?v=B was
        // told as arrived); every parameter asked for must be there with its value, as a navigation in the person's
        // browser requires (UserBrowserSurface.ReachedTarget).
        static string BareHost(string host) =>
            host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
        return requested.Scheme == observed.Scheme
            && string.Equals(BareHost(requested.Host), BareHost(observed.Host), StringComparison.OrdinalIgnoreCase)
            && observed.UserInfo.Length == 0
            && string.Equals(requested.AbsolutePath, observed.AbsolutePath, StringComparison.Ordinal)
            && UserBrowserSurface.KeepsAskedQuery(requested, observed);
    }

    private static string? ResolveBrowser(string browser)
    {
        if (browser is "opera" or "opera_gx")
            return ResolveOpera(browser);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        (string relative, string exe) = browser switch
        {
            "chrome" => (Path.Combine("Google", "Chrome", "Application"), "chrome.exe"),
            "edge" => (Path.Combine("Microsoft", "Edge", "Application"), "msedge.exe"),
            "brave" => (Path.Combine("BraveSoftware", "Brave-Browser", "Application"), "brave.exe"),
            _ => (string.Empty, string.Empty),
        };
        if (exe.Length == 0)
            return null;
        // The install locations Windows itself uses for these browsers (per-machine
        // Program Files editions and the per-user edition), the real binary only:
        // no launcher, no link.
        foreach (string directory in new[]
        {
            Path.Combine(programFiles, relative),
            Path.Combine(programFilesX86, relative),
            Path.Combine(local, relative),
        }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null)
                continue;
            string direct = Path.Combine(directory, exe);
            if (File.Exists(direct) && new FileInfo(direct).LinkTarget is null)
                return direct;
        }
        return null;
    }

    private static string? ResolveOpera(string browser)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string edition = browser == "opera_gx" ? "Opera GX" : "Opera";
        foreach (string directory in new[]
        {
            Path.Combine(local, "Programs", edition),
            Path.Combine(programFiles, edition),
            Path.Combine(programFilesX86, edition),
        }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null)
                continue;
            string direct = Path.Combine(directory, "opera.exe");
            if (File.Exists(direct) && new FileInfo(direct).LinkTarget is null)
                return direct;
            // Launch the real browser binary, not launcher.exe whose process
            // identity can disappear before its child owns the CDP session.
            string? versioned = Directory.EnumerateDirectories(directory)
                .Where(path => Version.TryParse(Path.GetFileName(path), out _)
                    && new DirectoryInfo(path).LinkTarget is null)
                .OrderByDescending(path => Version.Parse(Path.GetFileName(path)))
                .Select(path => Path.Combine(path, "opera.exe"))
                .FirstOrDefault(path => File.Exists(path) && new FileInfo(path).LinkTarget is null);
            if (versioned is not null)
                return versioned;
        }
        return null;
    }
}
