// Licensed under the MIT License. See LICENSE in the repository root.

using System.Diagnostics;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Puts short text on the system clipboard for a step the user finishes by pasting (workspace-vkog4).
/// Two routes, both taken: OSC 52 (the Wire Copy window and most terminals turn it into a real copy)
/// and the platform's own copy command when one is there (pbcopy, clip, wl-copy, xclip, xsel) —
/// macOS Terminal.app, for one, ignores OSC 52.
/// </summary>
internal static class SystemClipboard
{
    private const int CommandTimeoutMs = 2000;

    /// <summary>Copies <paramref name="text"/>; true when at least one route accepted it.</summary>
    internal static bool Copy(string text)
    {
        var viaTerminal = Osc52Clipboard.Copy(text);
        var viaCommand = false;
        foreach (var (file, args) in Commands())
        {
            if (TryRun(file, args, text))
            {
                viaCommand = true;
                break;
            }
        }

        return viaTerminal || viaCommand;
    }

    private static IEnumerable<(string File, string[] Args)> Commands()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return ("pbcopy", []);
        }
        else if (OperatingSystem.IsWindows())
        {
            yield return ("clip", []);
        }
        else
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            {
                yield return ("wl-copy", []);
            }

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            {
                yield return ("xclip", ["-selection", "clipboard"]);
                yield return ("xsel", ["--clipboard", "--input"]);
            }
        }
    }

    private static bool TryRun(string file, string[] args, string text)
    {
        try
        {
            // Unix: through sh so the tool's output goes to /dev/null — never into the terminal the TUI
            // draws on, and never a pipe that xclip's background child would hold open.
            var unix = !OperatingSystem.IsWindows();
            var psi = new ProcessStartInfo(unix ? "sh" : file)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = !unix,
                RedirectStandardError = !unix,
                CreateNoWindow = true,
            };
            if (unix)
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("command -v \"$0\" >/dev/null 2>&1 || exit 127; exec \"$0\" \"$@\" >/dev/null 2>&1");
                psi.ArgumentList.Add(file);
            }

            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            process.StandardInput.Write(text);
            process.StandardInput.Close();
            return process.WaitForExit(CommandTimeoutMs) && process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false; // not installed here: the other route still ran
        }
    }
}
