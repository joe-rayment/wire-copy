// <copyright file="SpeechProgram.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Globalization;

namespace WireCopy.Infrastructure.Speech;

/// <summary>
/// The computer's own speech program (workspace-76pwr): the one part of reading aloud
/// that differs per platform. On a Mac it is <c>say</c>, which speaks with the voices
/// macOS installs; elsewhere <c>espeak-ng</c> when it is on the PATH. Both read the text
/// from standard input and speak it as they go, so nothing is rendered ahead of time and
/// nothing is kept.
/// </summary>
internal sealed class SpeechProgram
{
    /// <summary>
    /// Environment variable naming a program to use as <c>say</c>, whatever the platform:
    /// how the macOS path is exercised on a computer that is not a Mac.
    /// </summary>
    public const string SayOverrideVariable = "WIRECOPY_SPEECH_SAY";

    /// <summary>The slowest rate offered, in words per minute.</summary>
    public const int SlowestRate = 120;

    /// <summary>The fastest rate offered, in words per minute.</summary>
    public const int FastestRate = 400;

    /// <summary>The rate used until one is chosen.</summary>
    public const int DefaultRate = 190;

    private const string MacSay = "/usr/bin/say";

    private SpeechProgram(Family kind, string path)
    {
        Kind = kind;
        Path = path;
    }

    /// <summary>Which command line the program takes.</summary>
    public enum Family
    {
        /// <summary>macOS <c>say</c>.</summary>
        Say,

        /// <summary><c>espeak-ng</c> (or <c>espeak</c>).</summary>
        Espeak,
    }

    /// <summary>Gets which command line the program takes.</summary>
    public Family Kind { get; }

    /// <summary>Gets the program's full path.</summary>
    public string Path { get; }

    /// <summary>Gets the name a person knows it by.</summary>
    public string Name => Kind == Family.Say ? "say" : System.IO.Path.GetFileName(Path);

    /// <summary>Gets a value indicating whether the program can list voices to choose from.</summary>
    public bool HasVoices => Kind == Family.Say;

    /// <summary>Finds this computer's speech program.</summary>
    /// <returns>The program, or null when the computer has none.</returns>
    public static SpeechProgram? Find()
    {
        var standIn = Environment.GetEnvironmentVariable(SayOverrideVariable);
        if (!string.IsNullOrWhiteSpace(standIn))
        {
            return File.Exists(standIn) ? new SpeechProgram(Family.Say, standIn) : null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return File.Exists(MacSay) ? new SpeechProgram(Family.Say, MacSay) : null;
        }

        foreach (var name in new[] { "espeak-ng", "espeak" })
        {
            if (OnPath(name) is { } found)
            {
                return new SpeechProgram(Family.Espeak, found);
            }
        }

        return null;
    }

    /// <summary>Keeps a rate inside what is offered.</summary>
    /// <param name="wordsPerMinute">The rate asked for.</param>
    /// <returns>The nearest rate offered.</returns>
    public static int ClampRate(int wordsPerMinute) => Math.Clamp(wordsPerMinute, SlowestRate, FastestRate);

    /// <summary>The arguments that make a program with voices list them.</summary>
    /// <returns>The argument list.</returns>
    public static IReadOnlyList<string> ListVoicesArguments() => ["-v", "?"];

    /// <summary>The arguments that make the program speak standard input.</summary>
    /// <param name="wordsPerMinute">The speaking rate.</param>
    /// <param name="voice">A voice by name, or null for the computer's own choice.</param>
    /// <returns>The argument list.</returns>
    public IReadOnlyList<string> SpeakArguments(int wordsPerMinute, string? voice)
    {
        var rate = ClampRate(wordsPerMinute).ToString(CultureInfo.InvariantCulture);
        var arguments = new List<string>();
        if (Kind == Family.Say)
        {
            // With no message and no -f, say speaks what arrives on standard input.
            arguments.Add("-r");
            arguments.Add(rate);
        }
        else
        {
            arguments.Add("--stdin");
            arguments.Add("-s");
            arguments.Add(rate);
        }

        if (!string.IsNullOrWhiteSpace(voice))
        {
            arguments.Add("-v");
            arguments.Add(voice);
        }

        return arguments;
    }

    private static string? OnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var folder in path.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = System.IO.Path.Combine(folder, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // A PATH entry that is not a path: skipped.
            }
        }

        return null;
    }
}
