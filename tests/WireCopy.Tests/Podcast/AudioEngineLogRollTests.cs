// Licensed under the MIT License. See LICENSE in the repository root.

using FluentAssertions;
using WireCopy.Infrastructure.Podcast.AudioEngine;
using Xunit;

namespace WireCopy.Tests.Podcast;

/// <summary>
/// audio-engine's output is appended to one file that nothing else trims, so it only grew.
/// It is set aside once it passes a size, keeping at most two files.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AudioEngineLogRollTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"audio-engine-log-test-{Guid.NewGuid():N}");

    public AudioEngineLogRollTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public void RollLogIfLarge_PastTheSize_SetsTheFileAsideAndReplacesTheOneBefore()
    {
        var log = Path.Combine(_dir, "audio-engine.log");
        File.WriteAllText(log + ".1", "the run before last");
        File.WriteAllText(log, new string('x', 200));

        AudioEngineLauncher.RollLogIfLarge(log, maxBytes: 100);

        File.Exists(log).Should().BeFalse("the next start appends to a new file");
        File.ReadAllText(log + ".1").Should().HaveLength(200, "the most recent output is kept to read");
        Directory.GetFiles(_dir).Should().HaveCount(1);
    }

    [Fact]
    public void RollLogIfLarge_WithinTheSize_LeavesTheFileAlone()
    {
        var log = Path.Combine(_dir, "audio-engine.log");
        File.WriteAllText(log, new string('x', 100));

        AudioEngineLauncher.RollLogIfLarge(log, maxBytes: 100);

        File.ReadAllText(log).Should().HaveLength(100);
        File.Exists(log + ".1").Should().BeFalse();
    }

    [Fact]
    public void RollLogIfLarge_NoFileYet_DoesNothing()
    {
        var log = Path.Combine(_dir, "missing", "audio-engine.log");

        var act = () => AudioEngineLauncher.RollLogIfLarge(log);

        act.Should().NotThrow();
        Directory.Exists(Path.GetDirectoryName(log)).Should().BeFalse();
    }
}
