using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using FreefallCore;

namespace Freefall.App;

internal static class AntigravityVisionCheck
{
    // The answer exists only in the image sent to the CLI. This check never captures a user window.
    internal static async Task<string> RunAsync(string path, string model, CancellationToken ct = default, bool retest = false)
    {
        var exe = await AntigravityCLI.ResolveAsync(path, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Install Antigravity CLI or check its path in Settings.");
        var config = AntigravityCLI.MakeLaunchConfig(model, "", exe);
        using var session = new AntigravitySession(() => config);
        if (retest)
        {
            await CheckImageAsync(session, ct).ConfigureAwait(false);
            await session.CheckConnectionAsync(ct).ConfigureAwait(false);
        }
        var result = await CheckImageAsync(session, ct).ConfigureAwait(false);
        return retest ? "Vision passed before and after a text retest in the same session. " + result : result;
    }

    private static async Task<string> CheckImageAsync(AntigravitySession session, CancellationToken ct)
    {
        string digits = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        using var frame = new Bitmap(640, 220);
        using (var graphics = Graphics.FromImage(frame))
        using (var font = new Font("Consolas", 108, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.White);
            graphics.DrawString(digits, font, Brushes.Black, 114, 42);
        }
        using var stream = new MemoryStream();
        frame.Save(stream, ImageFormat.Jpeg);
        return await session.CheckConnectionAsync(ct, stream.ToArray(), digits).ConfigureAwait(false);
    }
}
