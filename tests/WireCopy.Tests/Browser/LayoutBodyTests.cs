// Licensed under the MIT License. See LICENSE in the repository root.

using FluentAssertions;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Infrastructure.Browser;
using Xunit;

namespace WireCopy.Tests.Browser;

/// <summary>
/// The body layout-body.js marks in a page, read back from the HTML snapshot, and the
/// choice between it and the article extractor's body. (What the script finds in real
/// pages is checked in Chromium by shell/gates/probe-layout-body.mjs.)
/// </summary>
[Trait("Category", "Unit")]
public class LayoutBodyTests
{
    private const string Marked = """
        <html data-wc-body-title="Rivers &amp; Otters"><head><title>Rivers | Daily</title></head><body>
        <p data-wc-body="1" data-wc-body-t="Second paragraph, with &quot;quotes&quot; &amp; an&nbsp;nbsp.">ignored</p>
        <h2 data-wc-body="2" data-wc-body-h="2" data-wc-body-t="What changed" data-wc-body-start="">x</h2>
        <p data-wc-body="0" data-wc-body-t="  First   paragraph  here. ">y</p>
        <li data-wc-body="3" data-wc-body-t="• A list item">z</li>
        <p data-wc-body="4" data-wc-body-t="   ">blank text is no block</p>
        </body></html>
        """;

    [Fact]
    public void Read_NoMarks_IsNull()
    {
        LayoutBody.Read(null).Should().BeNull();
        LayoutBody.Read("<html><body><p>Nothing marked</p></body></html>").Should().BeNull();
    }

    [Fact]
    public void Read_TakesTheMarkedTextInOrder_HeadingsStartAndTitle()
    {
        var body = LayoutBody.Read(Marked)!;

        body.Title.Should().Be("Rivers & Otters");
        body.Paragraphs.Should().Equal(
            "First paragraph here.",
            "Second paragraph, with \"quotes\" & an nbsp.",
            "What changed",
            "• A list item");
        body.Headings.Should().Equal(2);
        body.Start.Should().Be(2);
        body.Words.Should().Be(3 + 7 + 4, "headings are not body words");
    }

    [Fact]
    public void ToContent_KeepsHeadingsAndStart_AndTakesTheBylineFromTheExtractor()
    {
        var extracted = ReadableContent.Create("Other", "text", new List<string> { "text" }, "Ana Brook", new DateTime(2026, 3, 4));

        var content = LayoutBody.Read(Marked)!.ToContent("Rivers | Daily", extracted);

        content.Title.Should().Be("Rivers & Otters");
        content.IsHeading(2).Should().BeTrue();
        content.IsHeading(1).Should().BeFalse();
        content.StartParagraph.Should().Be(2);
        content.Author.Should().Be("Ana Brook");
        content.PublishedDate.Should().Be(new DateTime(2026, 3, 4));
    }

    [Fact]
    public void ToContent_NoHeadline_UsesThePageTitle()
    {
        var body = new LayoutBodyText(string.Empty, new List<string> { "Only paragraph." }, Array.Empty<int>(), 0, 2);

        body.ToContent("Page title", null).Title.Should().Be("Page title");
        body.ToContent(null, null).Title.Should().Be("Untitled");
    }

    [Fact]
    public void ChooseBody_ToBeRead_TheLaidOutBodyWins()
    {
        var extracted = Content(300);
        var laidOut = LaidOut(280);

        var chosen = PageLoadPipeline.ChooseBody(extracted, fromTunedLayout: false, laidOut, "t", forReading: true);

        chosen!.Paragraphs.Should().Equal(laidOut.Paragraphs);
    }

    [Fact]
    public void ChooseBody_ToBeRead_ALayoutTunedForTheSiteWins()
    {
        var extracted = Content(300);

        PageLoadPipeline.ChooseBody(extracted, fromTunedLayout: true, LaidOut(400), "t", forReading: true)
            .Should().BeSameAs(extracted);
    }

    [Fact]
    public void ChooseBody_ToBeRead_ALaidOutBodyFarShorterThanTheArticleLoses()
    {
        var extracted = Content(1000);

        PageLoadPipeline.ChooseBody(extracted, fromTunedLayout: false, LaidOut(200), "t", forReading: true)
            .Should().BeSameAs(extracted, "it took a side column for the body");
    }

    [Fact]
    public void ChooseBody_Browsing_TheExtractorWins_AndTheLaidOutBodyOnlyFillsAGap()
    {
        var extracted = Content(50);

        PageLoadPipeline.ChooseBody(extracted, false, LaidOut(400), "t", forReading: false).Should().BeSameAs(extracted);
        PageLoadPipeline.ChooseBody(null, false, LaidOut(400), "t", forReading: false)!.WordCount.Should().Be(400);
        PageLoadPipeline.ChooseBody(null, false, LaidOut(LayoutBody.FallbackWords - 1), "t", forReading: false)
            .Should().BeNull("too little to stand in for an article");
        PageLoadPipeline.ChooseBody(null, false, null, "t", forReading: true).Should().BeNull();
    }

    [Fact]
    public void CreateWithHeadings_ClampsTheStartIntoTheContent()
    {
        ReadableContent.CreateWithHeadings("t", new List<string> { "a b", "c d" }, Array.Empty<int>(), startParagraph: 9)
            .StartParagraph.Should().Be(1);
        ReadableContent.CreateWithHeadings("t", new List<string> { "a b" }, Array.Empty<int>(), startParagraph: -3)
            .StartParagraph.Should().Be(0);
    }

    private static ReadableContent Content(int words)
    {
        var text = string.Join(' ', Enumerable.Repeat("word", words));
        return ReadableContent.Create("Extracted", text, new List<string> { text });
    }

    private static LayoutBodyText LaidOut(int words)
    {
        var text = string.Join(' ', Enumerable.Repeat("laid", words));
        return new LayoutBodyText("Laid out", new List<string> { "Heading", text }, new[] { 0 }, 0, words);
    }
}
