using System;
using System.IO;
using System.Reflection;
using DisplayKitBadApple;

if (args.Length != 1 && args.Length != 3)
    throw new ArgumentException("Probe <plugin.dll> [first frame + frame count for gray8 output]");
var plugin = Assembly.LoadFile(Path.GetFullPath(args[0]));
using var movie = new Movie(plugin.GetManifestResourceStream("movie.dkv") ?? throw new InvalidDataException());
movie.Index();
bool checkOnly = args.Length == 1;
using var output = checkOnly ? Stream.Null : Console.OpenStandardOutput();
if (checkOnly)
{
    int firstViewer = 1;
    foreach (var track in movie.Tracks)
    {
        if (movie.ForViewers(firstViewer) != track || movie.ForViewers(track.MaxViewers) != track)
            throw new InvalidDataException("Incorrect audience profile");
        firstViewer = track.MaxViewers + 1;
        Inspect(track, 0, track.FrameCount);
    }
}
else
{
    int start = int.Parse(args[1]), count = int.Parse(args[2]);
    if (start < 0 || count < 1 || count > movie.FrameCount - start) throw new ArgumentOutOfRangeException();
    Inspect(movie.ForViewers(1), start, count);
}

void Inspect(VideoTrack track, int start, int count)
{
    Console.Error.WriteLine($"Up to {track.MaxViewers} viewers, {track.Capacity} edges, {track.FramesPerSecond} fps");
    // Compare selection at equal wall times, with reproducible scheduling noise.
    foreach (int rate in new[] { 30, 60, 90 })
    {
        var rng = new Random(731);
        int oldBad = 0, newBad = 0, previous = -1;
        double last = 0;
        int samples = (int)Math.Min(rate * 180, (long)track.FrameCount * rate / track.FramesPerSecond);
        for (int i = 0; i < samples; i++)
        {
            double seconds = i == 0 ? 0 : (double)i / rate + (rng.NextDouble() - .5) * .004;
            int ideal = i * track.FramesPerSecond / rate;
            int frame = Math.Max(previous, track.FrameAt(seconds, seconds - last));
            if ((int)(seconds * track.FramesPerSecond) != ideal) oldBad++;
            if (frame != ideal) newBad++;
            previous = frame;
            last = seconds;
        }
        Console.Error.WriteLine($"{rate} Hz ±2 ms: off-cadence samples {oldBad} -> {newBad} / {samples}");
    }

    // Rasterize the same band transforms as the server at pixel centers. This
    // deliberately adds no smoothing or simulated Unity material effects.
    const int w = EdgePose.Width, h = EdgePose.Height;
    var pixels = checkOnly ? Array.Empty<byte>() : new byte[w * h];
    var packed = new ulong[track.Capacity];
    var whiteRows = new bool[h];
    int invalidFrames = 0;
    for (int frame = start; frame < start + count; frame++)
    {
        Array.Clear(pixels);
        Array.Clear(whiteRows);
        bool valid = true;
        int n = movie.ReadFrame(track, frame, packed);
        for (int j = 0; j < n; j++)
        {
            var edge = new EdgePose(packed[j]);
            int top = (int)Math.Round(edge.TopPercent * h / 100);
            int height = (int)Math.Round(edge.HeightScale * h);
            if (top < 0 || height <= 0 || top + height > h) throw new InvalidDataException("Invalid clip");
            double center = edge.BandPercent * (2 * w) / 100;
            if (center < 0 || center > w) throw new InvalidDataException("Clip misses the picture");
            double slope = -Math.Tan(edge.Degrees * Math.PI / 180) * h / height;
            for (int y = 0; y < height; y++)
            {
                // Every boundary on a scanline must change the fill, including
                // coincident pairs at narrow tips. A single wrong pair leaks a stripe.
                if (whiteRows[top + y] == edge.White && valid)
                {
                    Console.Error.WriteLine($"Non-alternating fill at frame {frame}, row {top + y}, edge {j}");
                    valid = false;
                    invalidFrames++;
                }
                whiteRows[top + y] = edge.White;
                if (checkOnly) continue;
                double boundary = center + slope * (y + .5 - height * .5);
                int x = Math.Clamp((int)Math.Ceiling(boundary - .5), 0, w);
                pixels.AsSpan((top + y) * w + x, w - x).Fill(edge.White ? (byte)255 : (byte)0);
            }
        }
        output.Write(pixels);
    }
    Console.Error.WriteLine($"Checked {count} frames, {invalidFrames} with paint order errors");
    if (invalidFrames > 0) Environment.ExitCode = 1;
}
