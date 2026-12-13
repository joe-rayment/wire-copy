// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Infrastructure.Browser.CommandHandlers;
using WireCopy.Infrastructure.Browser.UI;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// The live page stays out of the way until it is needed, and the app says when that is:
/// a site that wants a login, a robot check, or that blocked the load can only be answered
/// in the live page, so the key that shows it (<c>|</c>) becomes a <see cref="KeyCue"/> —
/// its hint pulses in the highlight colour on the rail, the link-tree footer, the status
/// line and the gate box — until the live page is out or the need has passed.
/// </summary>
public partial class BrowserOrchestrator
{
    // The page on screen stopped at a gate (captcha / login / blocked): its box stands in
    // for the page, and it is why the live-page key is cued. Null once a new load of
    // anything begins or the page arrives.
    private (string Url, HumanActionRequired Action)? _pageGate;

    // What the shell's rail was last told, so an unchanged render sends nothing.
    private (bool Summonable, KeyCue? Cue)? _railStateSent;

    /// <summary>
    /// The live-page cue for a human-action verdict, or null when showing the live page
    /// would not help: it is already out, or the verdict is one a person cannot answer in
    /// a browser (a region block), or — for a background fetch only — an uncertain one
    /// whose own hint is "retry".
    /// </summary>
    /// <param name="action">The verdict, or null for none.</param>
    /// <param name="onScreen">True when the verdict is about the page on screen, false for a background fetch.</param>
    /// <param name="livePageOut">True when the live page is already showing.</param>
    internal static KeyCue? LivePageCue(HumanActionRequired? action, bool onScreen, bool livePageOut)
    {
        if (action is null || livePageOut)
        {
            return null;
        }

        if (action.Variant == HumanActionVariant.RegionBlock
            || (action.Variant == HumanActionVariant.Generic && !onScreen))
        {
            return null;
        }

        var domain = string.IsNullOrWhiteSpace(action.Domain) ? "this site" : action.Domain;
        var what = action.Variant switch
        {
            HumanActionVariant.Captcha => "robot check",
            HumanActionVariant.Login => "login needed",
            HumanActionVariant.CookieConsent => "cookie banner",
            HumanActionVariant.TwoFactor => "code needed",
            HumanActionVariant.Paywall => "paywall",
            HumanActionVariant.RedirectLoop => "stuck redirecting",
            _ => "page blocked",
        };

        return new KeyCue
        {
            Key = KeyRegistry.KeyFor(CommandType.ToggleBrowserDock),
            Action = "live page",
            Reason = $"{what} at {domain}",
        };
    }

    /// <summary>The gate the page on screen stopped at, or null. Forgets one the user has left.</summary>
    private HumanActionRequired? ActivePageGate()
    {
        if (_pageGate is not { } gate)
        {
            return null;
        }

        if (_navigationService.CurrentPage?.Url != gate.Url)
        {
            _pageGate = null;
            return null;
        }

        return gate.Action;
    }

    /// <summary>
    /// The page on screen stopped at a gate: remember it, draw its box, and watch the
    /// browser for the gate clearing.
    /// </summary>
    private void ShowPageGate(HumanActionRequired action, string url, CancellationToken cancellationToken)
    {
        _pageGate = (url, action);
        RenderPageGate(action, url);
        StartHumanActionWatcher(url, action, cancellationToken);
    }

    /// <summary>Draws the gate box, with the live-page key cued while the live page is not out.</summary>
    private void RenderPageGate(HumanActionRequired action, string url)
    {
        var cue = CueFor(action, onScreen: true);
        if (_renderer is TerminalPageRenderer terminalRenderer)
        {
            terminalRenderer.KeyCue = cue;
        }

        _renderer.RenderHumanAction(action, url);
        PublishRailState(BrowserDockCommandHandler.IsSummonableUrl(url), cue);
    }

    /// <summary><see cref="LivePageCue"/> against this session; null when no live page can be shown at all.</summary>
    private KeyCue? CueFor(HumanActionRequired? action, bool onScreen)
    {
        if (action is null
            || _sidecarUnavailable
            || !_inputHandler.IsInteractive
            || _browserSession is not IBrowserSession session)
        {
            return null;
        }

        return LivePageCue(action, onScreen, session.IsWindowDocked);
    }

    /// <summary>
    /// Tells the shell's rail what the dock key can do and whether it is cued. Sent only
    /// when it changes; a no-op outside the shell.
    /// </summary>
    private void PublishRailState(bool summonable, KeyCue? cue)
    {
        if (_shellChannel is not { IsConnected: true } shell)
        {
            return;
        }

        var next = (summonable, cue);
        if (_railStateSent == next)
        {
            return;
        }

        _railStateSent = next;
        _ = shell.SendRailStateAsync(summonable, cue);
    }
}
