using System;
using System.Collections.Generic;
using System.IO;

namespace DisplayKitBadApple;

internal sealed class VideoTrack
{
    private readonly long[] offsets;
    public int MaxViewers { get; }
    public int Capacity { get; }
    public int FramesPerSecond { get; }
    public int FrameCount => offsets.Length;

    public VideoTrack(BinaryReader reader, int previousMax)
    {
        MaxViewers = reader.ReadUInt16();
        Capacity = reader.ReadUInt16();
        FramesPerSecond = reader.ReadUInt16();
        int frames = reader.ReadInt32();
        var stream = reader.BaseStream;
        if (MaxViewers <= previousMax || Capacity < 1 || Capacity > 224 ||
            FramesPerSecond < 1 || FramesPerSecond > 30 || frames < 1 || frames > (stream.Length - stream.Position) / 2)
            throw new InvalidDataException("Invalid video track header");

        offsets = new long[frames];
        for (int i = 0; i < frames; i++)
        {
            offsets[i] = stream.Position;
            int count = reader.ReadUInt16();
            if (count > Capacity || stream.Position + 8L * count > stream.Length)
                throw new InvalidDataException("Invalid edge count");
            stream.Position += 8 * count;
        }
    }

    public long Offset(int frame) => offsets[frame];

    // Sample the middle of this tick instead of sitting exactly on alternating
    // frame boundaries at 60 Hz. Never predict beyond half a movie frame.
    public int FrameAt(double seconds, double tick)
    {
        double phase = Math.Min(0.5, Math.Max(0, tick * FramesPerSecond * 0.5));
        return Math.Min((int)(seconds * FramesPerSecond + phase), FrameCount - 1);
    }
}

// DKV4 stores one shared audio stream followed by independently seekable video tracks.
internal sealed class Movie : IDisposable
{
    public const int PacketsPerSecond = 50, PacketSize = 200;
    private const int Header = 8;
    private readonly BinaryReader reader;
    private readonly List<VideoTrack> tracks = new();
    public IReadOnlyList<VideoTrack> Tracks => tracks;
    public int PacketCount { get; private set; }
    public int FrameCount => tracks[0].FrameCount;
    public double Duration => Math.Max(FrameCount / (double)tracks[0].FramesPerSecond, PacketCount / (double)PacketsPerSecond);

    public Movie(Stream source = null) =>
        reader = new BinaryReader(source ?? typeof(Movie).Assembly.GetManifestResourceStream("movie.dkv"));

    public void Index()
    {
        if (reader.ReadUInt32() != 0x34564b44) throw new InvalidDataException("Expected DKV4");
        var stream = reader.BaseStream;
        int bytes = reader.ReadInt32();
        if (bytes <= 0 || bytes % PacketSize != 0 || bytes > stream.Length - Header)
            throw new InvalidDataException("Invalid audio size");
        PacketCount = bytes / PacketSize;
        stream.Position += bytes;
        int trackCount = reader.ReadUInt16();
        if (trackCount == 0) throw new InvalidDataException("Missing video tracks");
        int previousMax = 0;
        for (int i = 0; i < trackCount; i++)
        {
            var track = new VideoTrack(reader, previousMax);
            tracks.Add(track);
            previousMax = track.MaxViewers;
            // Subsampling may leave a final partial frame on a slower track.
            if (Math.Abs((long)track.FrameCount * tracks[0].FramesPerSecond -
                         (long)FrameCount * track.FramesPerSecond) >= tracks[0].FramesPerSecond)
                throw new InvalidDataException("Mismatched video durations");
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing movie data");
    }

    public VideoTrack ForViewers(int count)
    {
        if (count > 0)
            foreach (var track in tracks)
                if (count <= track.MaxViewers) return track;
        throw new ArgumentOutOfRangeException(nameof(count));
    }

    public int ReadFrame(VideoTrack track, int frame, ulong[] target)
    {
        reader.BaseStream.Position = track.Offset(frame);
        int count = reader.ReadUInt16();
        for (int i = 0; i < count; i++) target[i] = reader.ReadUInt64();
        return count;
    }

    public void ReadPacket(int index, byte[] target)
    {
        if ((uint)index >= PacketCount) throw new ArgumentOutOfRangeException(nameof(index));
        reader.BaseStream.Position = Header + (long)index * PacketSize;
        if (reader.Read(target, 0, PacketSize) != PacketSize) throw new EndOfStreamException();
    }

    public void Dispose() => reader.Dispose();
}
