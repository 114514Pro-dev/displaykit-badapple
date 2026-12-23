using System;
using System.Collections.Generic;
using System.Linq;
using LabApi.Features.Wrappers;
using Mirror;
using UnityEngine;
using VoiceChat.Networking;
using Logger = LabApi.Features.Console.Logger;

namespace DisplayKitBadApple;

internal sealed class Viewer
{
    public readonly Player Player;
    public readonly NetworkConnectionToClient Connection;
    public double? SubscribedAt;
    public int Id => Connection.connectionId;
    public bool Connected => NetworkServer.connections.TryGetValue(Id, out var live)
                             && ReferenceEquals(live, Connection);

    public Viewer(Player player)
    {
        Player = player;
        Connection = player.ConnectionToClient;
    }
}

internal sealed class Playback : IDisposable
{
    private readonly List<Viewer> viewers;
    private readonly Screen screen = new();
    private readonly Movie movie;
    private readonly VideoTrack track;
    private readonly byte[] packet = new byte[Movie.PacketSize];
    private readonly int startSecond;
    private SpeakerToy speaker;
    private double requested, epoch;
    private int nextPacket, lastFrame = -1, drawn, skipped, droppedPackets;
    private bool playing;

    public string Status => $"{(playing ? "播放中" : "准备中")}，{viewers.Count} 人，{track.FramesPerSecond} 帧/秒";

    public Playback(Movie movie, List<Viewer> viewers, int startSecond, int budget)
    {
        this.movie = movie;
        this.viewers = viewers;
        track = movie.ForViewers(Math.Max(viewers.Count, budget));
        this.startSecond = startSecond;
    }

    public void Prepare()
    {
        requested = Time.realtimeSinceStartupAsDouble;
        var used = new HashSet<byte>(SpeakerToy.List.Where(s => !s.IsPrefab).Select(s => s.ControllerId));
        int id = byte.MaxValue;
        while (id > 0 && used.Contains((byte)id)) id--;
        if (id == 0) throw new InvalidOperationException("No available speaker controller");

        screen.Build(track.Capacity);
        speaker = SpeakerToy.Create(viewers[0].Player.ReferenceHub.transform.position, networkSpawn: false);
        speaker.ControllerId = (byte)id;
        speaker.IsSpatial = false;
        speaker.IsStatic = true;
        speaker.MinDistance = 0;
        speaker.MaxDistance = 10000;
        speaker.Volume = 0.75f;
        speaker.Spawn();
        Logger.Info($"DKVideo prepared viewers={viewers.Count} offset={startSecond} controller={id} fps={track.FramesPerSecond} edges={track.Capacity}");
    }

    public bool Remove(Player player)
    {
        for (int i = viewers.Count - 1; i >= 0; i--)
            if (ReferenceEquals(viewers[i].Player, player)) RemoveAt(i);
        return viewers.Count == 0;
    }

    public bool Detach(int playerId)
    {
        var viewer = viewers.Find(v => v.Connected && v.Player.PlayerId == playerId &&
                                       ReferenceEquals(v.Connection, v.Player.ConnectionToClient));
        if (viewer == null) return false;
        Remove(viewer.Player);
        return true;
    }

    public bool Empty => viewers.Count == 0;

    private void RemoveAt(int index)
    {
        screen.Remove(viewers[index]);
        viewers.RemoveAt(index);
    }

    internal bool WaitingForCanvas(double now)
    {
        // Stagger construction packets. Keep the baseline immutable until
        // each remaining connection has acknowledged its own construction.
        bool waiting = false, sent = false;
        for (int i = viewers.Count - 1; i >= 0; i--)
        {
            var viewer = viewers[i];
            if (!viewer.SubscribedAt.HasValue)
            {
                if (!sent)
                {
                    screen.Subscribe(viewer);
                    viewer.SubscribedAt = now;
                    sent = true;
                }
                waiting = true;
                continue;
            }
            if (screen.Ready(viewer)) continue;
            if (now - viewer.SubscribedAt.Value < 8) { waiting = true; continue; }
            Logger.Warn($"DKVideo ACK timeout connection={viewer.Id}");
            RemoveAt(i);
        }
        return waiting;
    }

    public bool Tick()
    {
        double now = Time.realtimeSinceStartupAsDouble;
        for (int i = viewers.Count - 1; i >= 0; i--)
        {
            var v = viewers[i];
            if (!v.Connected || !ReferenceEquals(v.Connection, v.Player.ConnectionToClient))
                RemoveAt(i);
        }
        if (viewers.Count == 0 || speaker.IsDestroyed) return false;

        if (!playing)
        {
            if (WaitingForCanvas(now)) return true;
            if (viewers.Count == 0) return false;
            nextPacket = startSecond * Movie.PacketsPerSecond;
            epoch = now - startSecond;
            playing = true;
            foreach (var viewer in viewers) screen.Reveal(viewer);
            Logger.Info($"DKVideo playing viewers={viewers.Count} ackMs={(now-requested)*1000:F0}");
        }

        double seconds = now - epoch;
        if (seconds >= movie.Duration) return false;
        int index = Math.Max(lastFrame, track.FrameAt(seconds, Time.unscaledDeltaTime));
        if (index != lastFrame)
        {
            screen.Draw(movie, track, index);
            if (lastFrame >= 0) skipped += index - lastFrame - 1;
            lastFrame = index;
            drawn++;
        }

        int due = Math.Min((int)(seconds * Movie.PacketsPerSecond), movie.PacketCount - 1);
        // A stalled server must not enqueue seconds of stale audio on recovery.
        if (due - nextPacket > 4)
        {
            droppedPackets += due - 4 - nextPacket;
            nextPacket = due - 4;
        }
        while (nextPacket <= due)
        {
            movie.ReadPacket(nextPacket++, packet);
            var message = new AudioMessage(speaker.ControllerId, packet, packet.Length);
            foreach (var viewer in viewers) viewer.Connection.Send(message);
        }
        return true;
    }

    public void Dispose()
    {
        foreach (var viewer in viewers)
            if (!viewer.Connected) screen.Remove(viewer);
        viewers.Clear();
        screen.Dispose();
        if (speaker != null && !speaker.IsDestroyed) speaker.Destroy();
        speaker = null;
        Logger.Info($"DKVideo closed offset={startSecond} lastFrame={lastFrame} drawn={drawn} skipped={skipped} droppedPackets={droppedPackets}");
    }
}
