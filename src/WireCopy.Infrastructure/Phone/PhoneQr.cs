// <copyright file="PhoneQr.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Text;
using Net.Codecrete.QrCodeGenerator;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// Draws the code a phone scans (workspace-20vcl) out of terminal characters: each
/// character cell is one module wide and two modules tall (upper half block, with the
/// top module as its foreground and the bottom one as its background), black on white
/// with the four-module quiet margin scanners expect. Colours are fixed (16 and 231 of
/// the 256-colour set), so no theme can turn the code green-on-black and unreadable.
/// </summary>
public static class PhoneQr
{
    private const int Quiet = 4;
    private const string Black = "16";
    private const string White = "231";

    /// <summary>The code for a text, as terminal lines.</summary>
    /// <param name="text">What the phone reads. Upper-case letters, digits and <c>$%*+-./:</c> keep the code small.</param>
    /// <returns>The lines (each ends with a colour reset) and how many columns each occupies.</returns>
    public static (IReadOnlyList<string> Lines, int Columns) Render(string text)
    {
        var qr = QrCode.EncodeText(text, QrCode.Ecc.Medium);
        var size = qr.Size + (2 * Quiet);
        bool Dark(int x, int y) => qr.GetModule(x - Quiet, y - Quiet); // outside the code: light

        var lines = new List<string>((size + 1) / 2);
        for (var y = 0; y < size; y += 2)
        {
            var sb = new StringBuilder(size * 12);
            string? lastTop = null, lastBottom = null;
            for (var x = 0; x < size; x++)
            {
                var top = Dark(x, y) ? Black : White;
                var bottom = y + 1 < size && Dark(x, y + 1) ? Black : White;
                if (top != lastTop || bottom != lastBottom)
                {
                    sb.Append("\x1b[38;5;").Append(top).Append(";48;5;").Append(bottom).Append('m');
                    lastTop = top;
                    lastBottom = bottom;
                }

                sb.Append('▀');
            }

            sb.Append("\x1b[0m");
            lines.Add(sb.ToString());
        }

        return (lines, size);
    }
}
