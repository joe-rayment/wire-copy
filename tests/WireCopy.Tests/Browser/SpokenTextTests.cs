// Licensed under the MIT License. See LICENSE in the repository root.

using FluentAssertions;
using WireCopy.Infrastructure.Speech;
using Xunit;

namespace WireCopy.Tests.Browser;

/// <summary>What reading aloud says for a paragraph as the reader shows it.</summary>
[Trait("Category", "Unit")]
public class SpokenTextTests
{
    [Theory]
    [InlineData("• A list item.", "A list item.")]
    [InlineData("interval · 30 · Seconds between checks", "interval, 30, Seconds between checks")]
    [InlineData("See https://example.com/a for more [12].", "See link for more .")]
    [InlineData("  #  ", "")]
    public void For_SaysTheWordsNotTheMarks(string shown, string said)
    {
        SpokenText.For(shown).Should().Be(said);
    }
}
