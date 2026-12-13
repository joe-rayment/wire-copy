// Licensed under the MIT License. See LICENSE in the repository root.

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Browser;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI;
using WireCopy.Infrastructure.Browser.UI.Renderers;
using Xunit;

namespace WireCopy.Tests.Browser;

/// <summary>
/// The key cue: the live page starts hidden, so when a site wants a login or a robot
/// check the key that shows it is drawn as the one the person probably needs — and only
/// then. These pin WHEN the live-page key is cued and that the terminal really marks it
/// (SGR 53, which the shell's terminal pane turns into the pulse).
/// </summary>
[Trait("Category", "Unit")]
[Collection(WireCopy.Tests.ConsoleSerialCollection.Name)]
public class KeyCueTests
{
    private const string CueSgr = "\x1b[53;1m";

    [Theory]
    [InlineData(HumanActionVariant.Captcha)]
    [InlineData(HumanActionVariant.Login)]
    [InlineData(HumanActionVariant.CookieConsent)]
    [InlineData(HumanActionVariant.TwoFactor)]
    [InlineData(HumanActionVariant.Paywall)]
    [InlineData(HumanActionVariant.RedirectLoop)]
    public void LivePageCue_AGateAPersonCanAnswerInTheBrowser_CuesTheLivePageKey(HumanActionVariant variant)
    {
        foreach (var onScreen in new[] { true, false })
        {
            var cue = BrowserOrchestrator.LivePageCue(
                new HumanActionRequired(variant, "nytimes.com"), onScreen, livePageOut: false);

            cue.Should().NotBeNull($"{variant} can only be answered in the live page");
            cue!.Key.Should().Be("|");
            cue.Action.Should().Be("live page");
            cue.Reason.Should().EndWith("at nytimes.com", "the cue says where, so the person knows why it lit");
        }
    }

    [Fact]
    public void LivePageCue_NoGate_NoCue()
    {
        BrowserOrchestrator.LivePageCue(null, onScreen: true, livePageOut: false).Should().BeNull();
    }

    [Fact]
    public void LivePageCue_LivePageAlreadyOut_NoCue()
    {
        // A cue for something already on screen is noise; this is also what puts the
        // cue out the moment the person presses the key.
        BrowserOrchestrator.LivePageCue(
            new HumanActionRequired(HumanActionVariant.Captcha, "nytimes.com"), onScreen: true, livePageOut: true)
            .Should().BeNull();
    }

    [Fact]
    public void LivePageCue_RegionBlock_NoCue()
    {
        // Nothing a person can do in a browser about HTTP 451.
        foreach (var onScreen in new[] { true, false })
        {
            BrowserOrchestrator.LivePageCue(
                new HumanActionRequired(HumanActionVariant.RegionBlock, "nytimes.com"), onScreen, livePageOut: false)
                .Should().BeNull();
        }
    }

    [Fact]
    public void LivePageCue_UncertainVerdict_CuesOnlyForThePageOnScreen()
    {
        var generic = new HumanActionRequired(HumanActionVariant.Generic, "nytimes.com");

        // On screen the box itself says "open it in your browser"…
        BrowserOrchestrator.LivePageCue(generic, onScreen: true, livePageOut: false).Should().NotBeNull();

        // …but a background fetch's uncertain verdict offers "retry", not the live page.
        BrowserOrchestrator.LivePageCue(generic, onScreen: false, livePageOut: false).Should().BeNull();
    }

    [Fact]
    public void StatusLine_AlertKeyIsDrawnAsTheCue_OnlyWhileCued()
    {
        var action = new HumanActionRequired(HumanActionVariant.Captcha, "nytimes.com");
        var palette = BuiltInThemes.Get(ThemeName.Phosphor);

        var cued = StatusBarRenderer.FormatStatusLine(
            StatusBarRenderer.ComposeStatusLine(
                new NavigationContext { ViewMode = ViewMode.Readable },
                ViewMode.Readable,
                120,
                requiredAction: action,
                keyCue: BrowserOrchestrator.LivePageCue(action, onScreen: false, livePageOut: false)),
            palette);
        var plain = StatusBarRenderer.FormatStatusLine(
            StatusBarRenderer.ComposeStatusLine(
                new NavigationContext { ViewMode = ViewMode.Readable },
                ViewMode.Readable,
                120,
                requiredAction: action),
            palette);

        cued.Should().Contain($"{CueSgr}{palette.GetWarningFg().AnsiBg}\x1b[38;5;16m | \x1b[0m", "the cued key is a block in the warning colour, marked for the pulse");
        plain.Should().NotContain("\x1b[53", "without a cue the alert's key is an ordinary key hint");
        plain.Should().Contain("|");
    }

    [Fact]
    public void StatusLine_CueForAnotherKey_LeavesTheAlertKeyAlone()
    {
        // The uncertain verdict's alert offers Shift+R; a live-page cue must not light it.
        var line = StatusBarRenderer.FormatStatusLine(
            StatusBarRenderer.ComposeStatusLine(
                new NavigationContext { ViewMode = ViewMode.Readable },
                ViewMode.Readable,
                120,
                requiredAction: new HumanActionRequired(HumanActionVariant.Generic, "nytimes.com"),
                keyCue: new KeyCue { Key = "|", Action = "live page" }),
            BuiltInThemes.Get(ThemeName.Phosphor));

        line.Should().NotContain("\x1b[53");
    }

    [Theory]
    [InlineData(HumanActionVariant.Captcha)]
    [InlineData(HumanActionVariant.Login)]
    [InlineData(HumanActionVariant.CookieConsent)]
    [InlineData(HumanActionVariant.TwoFactor)]
    [InlineData(HumanActionVariant.Paywall)]
    [InlineData(HumanActionVariant.RedirectLoop)]
    [InlineData(HumanActionVariant.Generic)]
    public void GateBox_OffersTheLivePageKey_AndDrawsItAsTheCue(HumanActionVariant variant)
    {
        var action = new HumanActionRequired(variant, "subdomain.nytimes.com");
        var cue = BrowserOrchestrator.LivePageCue(action, onScreen: true, livePageOut: false);

        var cued = RenderGateBox(action, cue);
        var plain = RenderGateBox(action, cue: null);

        cued.Should().Contain($"{CueSgr}", $"the {variant} box must point at the live page while it is hidden");
        cued.Should().Contain(" | \x1b[0m");
        plain.Should().NotContain("\x1b[53", "with the live page out the box's key is an ordinary hint again");
        plain.Should().Contain("|");
    }

    [Fact]
    public void GateBox_RegionBlock_HasNoLivePageKeyToCue()
    {
        var box = RenderGateBox(
            new HumanActionRequired(HumanActionVariant.RegionBlock, "nytimes.com"),
            new KeyCue { Key = "|", Action = "live page" });

        box.Should().NotContain("\x1b[53");
    }

    private static string RenderGateBox(HumanActionRequired action, KeyCue? cue)
    {
        var theme = Substitute.For<IThemeProvider>();
        theme.CurrentTheme.Returns(ThemeName.Phosphor);
        var renderer = new TerminalPageRenderer(theme, NullLogger<TerminalPageRenderer>.Instance) { KeyCue = cue };

        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            renderer.RenderHumanAction(action, "https://subdomain.nytimes.com/2026/05/01/article.html");
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        return sw.ToString();
    }
}
