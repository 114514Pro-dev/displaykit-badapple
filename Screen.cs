using System;
using DisplayKit.Elements;
using DisplayKit.Enums;
using DisplayKit.Messages;
using Mirror;
using UnityEngine;
using UnityEngine.UIElements;
using Logger = LabApi.Features.Console.Logger;

namespace DisplayKitBadApple;

internal sealed class Screen : IDisposable
{
    private DisplayCanvas canvas;
    private DisplayElement[] bands, painters;
    private ulong[] incoming, current;
    private EdgePose[] poses;
    private int visible;
    private static readonly Translate Offscreen = new(new Length(0), Length.Percent(-120));

    public void Build(int capacity)
    {
        bands = new DisplayElement[capacity];
        painters = new DisplayElement[capacity];
        incoming = new ulong[capacity];
        current = new ulong[capacity];
        poses = new EdgePose[capacity];
        canvas = DisplayCanvas.Create();
        canvas.SortOrder = 311;
        canvas.DefaultVisibility = CanvasVisibility.Hidden;
        canvas.Flex.Grow = 1;
        canvas.Background.Color = Color.black;
        var stage = canvas.AddElement();
        stage.Position.Position = Position.Absolute;
        stage.Position.Top = stage.Position.Bottom = 0;
        stage.Position.Left = stage.Position.Right = Length.Percent(12.5f);
        stage.Display.Overflow = Overflow.Hidden;
        for (int i = 0; i < bands.Length; i++)
        {
            var band = bands[i] = stage.AddElement();
            band.Position.Position = Position.Absolute;
            // The clip covers the entire stage for any midpoint in [0, width].
            band.Position.Left = Length.Percent(-100);
            band.Size.Width = Length.Percent(200);
            band.Size.Height = Length.Percent(100);
            band.Display.Overflow = Overflow.Hidden;
            band.Transform.TransformOrigin = new TransformOrigin(new Length(0), new Length(0));
            band.Transform.Translate = Offscreen;

            var painter = painters[i] = band.AddElement();
            painter.Position.Position = Position.Absolute;
            painter.Position.Top = Length.Percent(-100);
            painter.Position.Left = Length.Percent(50);
            painter.Size.Width = Length.Percent(100);
            painter.Size.Height = Length.Percent(300);
            painter.Transform.TransformOrigin = new TransformOrigin(new Length(0), Length.Percent(50));
        }
        using var writer = NetworkWriterPool.Get();
        canvas.InternalSerialize(writer, true);
        Logger.Info($"DKVideo constructBytes={writer.Position + NetworkMessages.IdSize}");
    }

    public void Subscribe(Viewer viewer) => canvas.Spawn(viewer.Id);

    public bool Ready(Viewer viewer) => canvas.Observers.TryGetValue(viewer.Id, out var state)
                                        && state == ObserverStatus.Constructed;

    public void Reveal(Viewer viewer) => canvas.Show(viewer.Id);

    public void Remove(Viewer viewer)
    {
        if (canvas == null || !canvas.Observers.Remove(viewer.Id) || !viewer.Connected || !canvas.Id.HasValue) return;
        // DK exposes per-observer visibility, but only global destruction.
        viewer.Connection.Send(new DestroyCanvasMessage { Id = canvas.Id.Value });
    }

    public void Draw(Movie movie, VideoTrack track, int frame)
    {
        // Draw order matters. Each edge paints its own colour through to the
        // right margin, then subsequent edges cut the holes back out.
        int count = movie.ReadFrame(track, frame, incoming);
        for (int i = 0; i < count; i++)
        {
            ulong bits = incoming[i];
            if (i < visible && bits == current[i]) continue;
            var edge = new EdgePose(bits);
            var band = bands[i];
            var painter = painters[i];
            if (!band.HasChanges) band.Transform.ResetDirty();
            if (!painter.HasChanges) painter.Transform.ResetDirty();
            bool fresh = i >= visible;
            var old = poses[i];
            if (fresh || edge.TopPercent != old.TopPercent || edge.BandPercent != old.BandPercent)
                band.Transform.Translate = new Translate(Length.Percent(edge.BandPercent), Length.Percent(edge.TopPercent));
            if (fresh || edge.HeightScale != old.HeightScale)
                band.Transform.Scale = new Scale(new Vector2(1, edge.HeightScale));
            if (fresh || edge.Degrees != old.Degrees)
                painter.Transform.Rotate = new UnityEngine.UIElements.Rotate(new Angle(edge.Degrees, AngleUnit.Degree));
            if (fresh || edge.White != old.White) painter.Background.Color = edge.White ? Color.white : Color.black;
            poses[i] = edge;
            current[i] = bits;
        }
        for (int i = count; i < visible; i++) bands[i].Transform.Translate = Offscreen;
        visible = count;
    }

    public void Dispose()
    {
        canvas?.Destroy();
        canvas = null;
    }
}
