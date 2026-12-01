using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace Vakage.Core.Library;

/// <summary>Reads the text out of a file: a picture by OCR, a PDF by its text layer (or OCR for a scan).</summary>
public interface ITextReader
{
    /// <summary>Why it cannot read, or null when it can.</summary>
    string? Unavailable { get; }

    /// <summary>The text, empty when there is none; null when the file could not be read.</summary>
    string? Read(string path);
}

/// <summary>
/// Text through Eidokanon (<c>Eidokanon --extract file --stdout</c>), the
/// Tekhnexos toolset that reads PDFs and pictures. Found on PATH or in
/// <c>C:\TKHN\Eidokanon</c>; without it, nothing is turned into text.
/// </summary>
public sealed class EidokanonTextReader(string languages = "por+eng") : ITextReader
{
    private readonly string? _exe = Find();

    public string? Unavailable => _exe is null ? "Eidokanon is not installed, so no file can be turned into text." : null;

    private static string? Find()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                     .Append(@"C:\TKHN\Eidokanon"))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "Eidokanon.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry.
            }
        }
        return null;
    }

    public string? Read(string path)
    {
        if (_exe is null) return null;
        var start = new ProcessStartInfo(_exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("--extract");
        start.ArgumentList.Add(path);
        // A PDF comes back as Markdown (Eidokanon's document reading), which is
        // what is kept when the PDF itself is let go.
        start.ArgumentList.Add("--lang");
        start.ArgumentList.Add(languages);
        start.ArgumentList.Add("--stdout");
        using var process = Process.Start(start);
        if (process is null) return null;
        var stdout = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return null;
        }
        return process.ExitCode == 0 ? stdout.Result.Trim() : null;
    }
}

/// <summary>The small pictures kept in place of irrelevant images and videos.</summary>
public static class Thumbnails
{
    public const int MaxSide = 240;
    public const int Quality = 60;

    /// <summary>A small JPEG of a picture; false when the picture cannot be decoded (HEIC, say).</summary>
    public static bool FromImage(string source, string target)
    {
        using var original = SKBitmap.Decode(source);
        if (original is null) return false;
        var scale = Math.Min(1.0, (double)MaxSide / Math.Max(original.Width, original.Height));
        var info = new SKImageInfo(Math.Max(1, (int)(original.Width * scale)), Math.Max(1, (int)(original.Height * scale)));
        using var small = original.Resize(info, SKFilterQuality.Medium);
        if (small is null) return false;
        using var image = SKImage.FromBitmap(small);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, Quality);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var file = File.Create(target);
        data.SaveTo(file);
        return true;
    }

    private static readonly SemaphoreSlim VideoJobs = new(2, 2);
    private static readonly Regex DurationPattern = new(@"Duration:\s*(\d+):(\d\d):(\d\d(?:\.\d+)?)", RegexOptions.CultureInvariant);

    /// <summary>
    /// Moments to try for a still, middle first. A video often opens on black,
    /// so the start is only the last try. A clip too short to have a middle
    /// uses its first moment.
    /// </summary>
    public static IReadOnlyList<double> FrameMoments(double? durationSeconds)
    {
        if (durationSeconds is not { } duration || duration < 0.4)
            return [0];
        var last = Math.Max(0, duration - 0.05);
        var picked = new List<double>();
        foreach (var portion in new[] { 0.50, 0.30, 0.70, 0.15, 0.85, 0.02 })
        {
            var moment = Math.Clamp(duration * portion, 0, last);
            if (picked.Any(earlier => Math.Abs(earlier - moment) < 0.15)) continue;
            picked.Add(moment);
        }
        return picked;
    }

    /// <summary>True when nearly every sampled pixel is black, so another moment is worth trying.</summary>
    public static bool MostlyBlack(string path)
    {
        using var bitmap = SKBitmap.Decode(path);
        if (bitmap is null || bitmap.Width == 0 || bitmap.Height == 0) return false;
        long sum = 0;
        var dark = 0;
        var count = 0;
        var stepX = Math.Max(1, bitmap.Width / 24);
        var stepY = Math.Max(1, bitmap.Height / 24);
        for (var y = 0; y < bitmap.Height; y += stepY)
        {
            for (var x = 0; x < bitmap.Width; x += stepX)
            {
                var color = bitmap.GetPixel(x, y);
                var luma = (color.Red * 299 + color.Green * 587 + color.Blue * 114) / 1000;
                sum += luma;
                if (luma < 28) dark++;
                count++;
            }
        }
        return count >= 16 && dark * 100 / count >= 97 && sum / count < 28;
    }

    /// <summary>
    /// A small JPEG of a video, by ffmpeg: a frame from the middle, or another
    /// moment when that frame is black. False without ffmpeg or on failure.
    /// </summary>
    public static bool FromVideo(string source, string target, int maxSide = MaxSide)
    {
        var held = false;
        // The temporary name has to end in .jpg: ffmpeg picks the format from it.
        var part = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + ".part.jpg");
        try
        {
            VideoJobs.Wait();
            held = true;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var moments = FrameMoments(ProbeDuration(source));
            var kept = false;
            for (var i = 0; i < moments.Count; i++)
            {
                if (!GrabFrame(source, part, moments[i], maxSide)) continue;
                kept = true;
                File.Move(part, target, overwrite: true);
                if (!MostlyBlack(target) || i == moments.Count - 1) return true;
            }
            return kept && File.Exists(target) && new FileInfo(target).Length > 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // no ffmpeg on PATH
        }
        catch (IOException)
        {
            return File.Exists(target) && new FileInfo(target).Length > 0;
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { }
            if (held) VideoJobs.Release();
        }
    }

    private static double? ProbeDuration(string source)
    {
        var probe = Run("ffprobe",
            ["-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", source],
            TimeSpan.FromSeconds(30));
        if (probe is { Code: 0 }
            && double.TryParse(probe.Value.Stdout.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0)
            return seconds;

        var banner = Run("ffmpeg", ["-hide_banner", "-i", source], TimeSpan.FromSeconds(30));
        if (banner is null) return null;
        var match = DurationPattern.Match(banner.Value.Stderr);
        if (!match.Success) return null;
        var hours = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minutes = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var secs = double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var total = hours * 3600 + minutes * 60 + secs;
        return total > 0 ? total : null;
    }

    private static bool GrabFrame(string source, string target, double seconds, int maxSide)
    {
        var stamp = seconds.ToString("0.###", CultureInfo.InvariantCulture);
        var side = Math.Clamp(maxSide, 16, 1280);
        // -ss after -i lands on that moment. Before -i it stops on an earlier keyframe, often the black opening.
        var run = Run("ffmpeg",
        [
            "-hide_banner", "-loglevel", "error", "-y", "-i", source, "-ss", stamp,
            "-frames:v", "1", "-vf", $"scale='min({side},iw)':-2", "-q:v", "6", target,
        ], TimeSpan.FromMinutes(1));
        return run is { Code: 0 } && File.Exists(target) && new FileInfo(target).Length > 0;
    }

    private static (int Code, string Stdout, string Stderr)? Run(string file, IReadOnlyList<string> args, TimeSpan timeout)
    {
        try
        {
            var start = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            return (process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Words of two letters or more: how much text a picture carries.</summary>
    public static int Words(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Count(char.IsLetter) >= 2);
}
