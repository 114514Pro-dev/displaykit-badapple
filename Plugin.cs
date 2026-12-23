using System;
using System.Collections.Generic;
using System.Linq;
using CommandSystem;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Events.Handlers;
using LabApi.Features.Wrappers;
using LabApi.Loader.Features.Plugins;
using Mirror.LiteNetLib4Mirror;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace DisplayKitBadApple;

public sealed class VideoPlugin : Plugin
{
    public override string Name => "DisplayKit Bad Apple";
    public override string Description => "Synchronized monochrome playback on a shared DisplayKit canvas";
    public override string Author => "114514Pro-dev";
    public override Version Version => new(1, 1, 0);
    public override Version RequiredApiVersion => new(LabApi.Features.LabApiProperties.CompiledVersion);
    internal static VideoPlugin Instance { get; private set; }
    private Movie movie;
    private Playback active;
    private Meter meter;

    public override void Enable()
    {
        movie = new Movie();
        movie.Index();
        Instance = this;
        PlayerEvents.ChangedRole += ChangedRole;
        PlayerEvents.Left += Left;
        ServerEvents.RoundEnded += Ended;
        ServerEvents.RoundRestarted += Reset;
        StaticUnityMethods.OnUpdate += Update;
        Logger.Info($"DKVideo ready frames={movie.FrameCount} packets={movie.PacketCount}");
    }

    public override void Disable()
    {
        Instance = null;
        StaticUnityMethods.OnUpdate -= Update;
        ServerEvents.RoundRestarted -= Reset;
        ServerEvents.RoundEnded -= Ended;
        PlayerEvents.Left -= Left;
        PlayerEvents.ChangedRole -= ChangedRole;
        Reset();
        movie?.Dispose();
    }

    private void ChangedRole(PlayerChangedRoleEventArgs ev) => Remove(ev.Player);
    private void Left(PlayerLeftEventArgs ev) => Remove(ev.Player);
    private void Ended(RoundEndedEventArgs ev) => Reset();

    private void Remove(Player player)
    {
        if (active?.Remove(player) == true) Stop();
    }

    private void Stop()
    {
        var previous = active;
        active = null;
        previous?.Dispose();
    }

    private void Reset()
    {
        meter?.Dispose();
        meter = null;
        Stop();
    }

    private void Update()
    {
        try
        {
            if (active != null && !active.Tick()) Stop();
            if (meter != null && !meter.Sample(active != null))
            {
                meter.Dispose();
                meter = null;
            }
        }
        catch (Exception error)
        {
            Logger.Error(error.ToString());
            Reset();
        }
    }

    private static List<Viewer> Resolve(string selector)
    {
        var players = Player.List.Where(p => p.IsReady && !p.IsHost && !p.IsNpc
                                             && p.ConnectionToClient != null).ToArray();
        // Never use global Spawn(). A screening has a closed guest list.
        if (selector == "all" || selector == "all+spectators" || selector == "solo")
        {
            var recipients = players.Where(p => p.IsAlive || selector == "all+spectators")
                .Select(p => new Viewer(p)).Where(v => v.Connected).ToList();
            if (selector == "solo" && recipients.Count != 1) return null;
            return recipients;
        }
        var viewers = new List<Viewer>();
        foreach (string token in selector.Split(','))
        {
            if (!int.TryParse(token, out int id)) return null;
            var target = players.FirstOrDefault(p => p.PlayerId == id);
            if (target == null || viewers.Any(v => v.Player == target)) return null;
            viewers.Add(new Viewer(target));
        }
        return viewers;
    }

    internal bool Run(ArraySegment<string> args, out string response)
    {
        response = "badapple play <all|all+spectators|solo|玩家编号[,编号...]> [起始秒] [按至少几人限流] | stop [玩家编号] | status | meter <solo|玩家编号|off>";
        if (args.Count == 0) return false;
        string action = args.At(0).ToLowerInvariant();
        if (action == "status" && args.Count == 1)
        {
            response = active?.Status ?? "当前没有播放。";
            return true;
        }
        if (action == "stop" && args.Count <= 2)
        {
            if (active == null) { response = "当前没有播放。"; return false; }
            if (args.Count == 2)
            {
                if (!int.TryParse(args.At(1), out int id) || !active.Detach(id))
                { response = "该玩家未参与本次播放。"; return false; }
                if (active.Empty) Stop();
                response = $"已为玩家 {id} 停止播放。";
                return true;
            }
            Stop();
            response = "已停止播放。";
            return true;
        }
        if (args.Count < 2 || args.Count > 4) return false;
        string selector = args.At(1).ToLowerInvariant();
        if (action == "meter" && args.Count == 2 && selector == "off")
        {
            meter?.Dispose();
            meter = null;
            response = "已停止带宽采样。";
            return true;
        }
        var viewers = Resolve(selector);
        if (viewers == null || viewers.Count == 0 || viewers.Any(v => !v.Connected))
        {
            response = "请选择在线玩家，编号不可重复。all 仅包括存活玩家，solo 要求只有一名存活玩家。";
            return false;
        }
        if (action == "meter" && args.Count == 2 && viewers.Count == 1)
        {
            if (!LiteNetLib4MirrorServer.Peers.TryGetValue(viewers[0].Id, out var peer))
            { response = "未找到该玩家的网络连接。"; return false; }
            meter?.Dispose();
            meter = new Meter(viewers[0], peer);
            response = "已开始采样该连接，最长五分钟。";
            return true;
        }
        if (action != "play") return false;
        if (active != null) { response = "已有播放进行中，请先停止。"; return false; }
        int offset = 0, budget = 1;
        if (args.Count >= 3 && (!int.TryParse(args.At(2), out offset) || offset < 0 || offset >= movie.Duration))
        { response = "起始秒超出影片范围。"; return false; }
        if (args.Count == 4 && (!int.TryParse(args.At(3), out budget) || budget < 1 || budget > ushort.MaxValue))
        { response = "限流人数须在 1 到 65535 之间。"; return false; }
        try
        {
            active = new Playback(movie, viewers, offset, budget);
            active.Prepare();
            response = active.Status + "。影片含快速闪烁画面。";
            return true;
        }
        catch (Exception error)
        {
            Logger.Error(error.ToString());
            Stop();
            response = "准备播放失败。";
            return false;
        }
    }
}

[CommandHandler(typeof(RemoteAdminCommandHandler))]
public sealed class VideoCommand : ICommand
{
    public string Command => "badapple";
    public string[] Aliases => Array.Empty<string>();
    public string Description => "向选定玩家同步播放黑白影片。";

    public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
    {
        if (!sender.CheckPermission(PlayerPermissions.Broadcasting, out response)) return false;
        if (VideoPlugin.Instance == null) { response = "播放器未启用。"; return false; }
        return VideoPlugin.Instance.Run(arguments, out response);
    }
}

internal sealed class Meter : IDisposable
{
    private readonly Viewer viewer;
    private readonly LiteNetLib.NetPeer peer;
    private readonly bool previous;
    private readonly double start;
    private double sample;
    private long bytes;

    public Meter(Viewer viewer, LiteNetLib.NetPeer peer)
    {
        this.viewer = viewer;
        this.peer = peer;
        previous = peer.NetManager.EnableStatistics;
        peer.NetManager.EnableStatistics = true;
        start = sample = Time.realtimeSinceStartupAsDouble;
        bytes = peer.Statistics.BytesSent;
    }

    public bool Sample(bool active)
    {
        double now = Time.realtimeSinceStartupAsDouble;
        if (!viewer.Connected || now - start >= 300) return false;
        if (now - sample >= 1)
        {
            long total = peer.Statistics.BytesSent;
            Logger.Info($"DKVideo meter id={viewer.Id} t={now-start:F2} active={active} sentKiBs={(total-bytes)/1024d/(now-sample):F2}");
            sample = now;
            bytes = total;
        }
        return true;
    }

    public void Dispose() => peer.NetManager.EnableStatistics = previous;
}
