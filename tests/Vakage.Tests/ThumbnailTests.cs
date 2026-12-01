using System.Diagnostics;
using Vakage.Core.Library;

namespace Vakage.Tests;

public sealed class ThumbnailTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vakage-thumbs-" + Guid.NewGuid().ToString("N"));

    public ThumbnailTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_still_is_taken_from_the_middle_before_the_start()
    {
        var moments = Thumbnails.FrameMoments(10);
        Assert.Equal(5, moments[0], precision: 3);
        Assert.DoesNotContain(moments.Take(moments.Count - 1), m => m < 1);
        Assert.Equal(0, Assert.Single(Thumbnails.FrameMoments(null)));
        Assert.Equal(0, Assert.Single(Thumbnails.FrameMoments(0.2)));
    }

    [Fact]
    public void A_black_picture_is_told_from_one_with_something_in_it()
    {
        var black = Path.Combine(_dir, "black.jpg");
        var bright = Path.Combine(_dir, "bright.jpg");
        Assert.True(Thumbnails.FromImage(WriteBmp("black.bmp", 0, 0, 0), black));
        Assert.True(Thumbnails.FromImage(WriteBmp("bright.bmp", 220, 40, 40), bright));
        Assert.True(Thumbnails.MostlyBlack(black));
        Assert.False(Thumbnails.MostlyBlack(bright));
    }

    [Fact]
    public void A_video_still_skips_a_black_opening_and_keeps_a_later_moment()
    {
        if (!FfmpegWorks()) return;

        var coloured = WriteClip("coloured.mp4", blackSeconds: 0.6, colourSeconds: 2.4);
        var colouredStill = Path.Combine(_dir, "coloured.jpg");
        Assert.True(Thumbnails.FromVideo(coloured, colouredStill));
        Assert.False(Thumbnails.MostlyBlack(colouredStill));

        // Black for most of the clip, with the picture only near the end.
        var late = WriteClip("late.mp4", blackSeconds: 3.2, colourSeconds: 0.8);
        var lateStill = Path.Combine(_dir, "late.jpg");
        Assert.True(Thumbnails.FromVideo(late, lateStill));
        Assert.False(Thumbnails.MostlyBlack(lateStill));
    }

    private string WriteBmp(string name, byte r, byte g, byte b)
    {
        const int width = 32;
        const int height = 32;
        var row = (width * 3 + 3) & ~3;
        var pixels = row * height;
        var path = Path.Combine(_dir, name);
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)'B');
        writer.Write((byte)'M');
        writer.Write(54 + pixels);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short)1);
        writer.Write((short)24);
        writer.Write(0);
        writer.Write(pixels);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        var pad = new byte[row - width * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                writer.Write(b);
                writer.Write(g);
                writer.Write(r);
            }
            writer.Write(pad);
        }
        return path;
    }

    private string WriteClip(string name, double blackSeconds, double colourSeconds)
    {
        var path = Path.Combine(_dir, name);
        var filter =
            $"[0:v][1:v]concat=n=2:v=1:a=0,format=yuv420p";
        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"color=c=black:s=160x120:r=10:d={blackSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            "-f", "lavfi", "-i", $"color=c=red:s=160x120:r=10:d={colourSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            "-filter_complex", filter, path,
        })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start);
        Assert.NotNull(process);
        process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return path;
    }

    private static bool FfmpegWorks()
    {
        try
        {
            var start = new ProcessStartInfo("ffmpeg", "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
