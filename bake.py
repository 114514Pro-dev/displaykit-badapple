"""Prepare a local 4:3 movie for the 15.0 DisplayKit player. No runtime codecs."""
import argparse
import heapq
import io
from pathlib import Path
import struct
import subprocess

import cv2
import numpy as np

WIDTH, HEIGHT = 1440, 1080
# (audience limit, edge limit, frame rate). Every track has the same clock.
TRACKS = [(2, 224, 30), (4, 160, 20), (8, 112, 15), (12, 80, 15),
          (24, 56, 10), (65535, 32, 6)]
X_SCALE = 16
WHITE = 0x8000


class ContourCrossing(ValueError):
    pass


def order_edges(edges):
    """Paint towards the right. Only edges sharing a scanline constrain one another."""
    # Inserting at the right neighbour preserves all earlier constraints. There
    # is no need to split a long straight edge when another contour starts.
    order, active = [], []
    for edge in sorted(edges):
        top, bottom, x0, x1, _ = edge
        active = [other for other in active if other[1] > top]
        for i, other in enumerate(active):
            t, b, l, r, _ = other
            y = (top + min(bottom, b)) * .5
            if x0 + (x1 - x0) * ((y - top) / (bottom - top)) < l + (r - l) * ((y - t) / (b - t)):
                order.insert(order.index(other), edge)
                active.insert(i, edge)
                break
        else:
            active.append(edge)
            order.append(edge)
    return paint_order(order)


def paint_order(edges):
    """Resolve folded tips without changing vertices or adding display elements."""
    # Opposite edges can coincide or cross after simplification. Sorting solely
    # by x can then paint the wrong colour all the way to the next contour.
    # One bit per scanline tracks the colour to the right of the last edge.
    pending = [(edge, (1 << edge[1]) - (1 << edge[0])) for edge in edges]
    white_rows = 0
    result = []
    while pending:
        blocked = {0: 0, WHITE: 0}
        for index, ((top, bottom, x0, x1, color), rows) in enumerate(pending):
            same_color = white_rows if color else ~white_rows
            if rows & (same_color | blocked[color]):
                # Don't let a later edge of this colour overtake it on shared rows.
                blocked[color] |= rows
                continue
            result.append((x0, top, x1, bottom | color))
            white_rows ^= rows
            pending.pop(index)
            break
        else:
            raise ContourCrossing("Contour crossings cannot be painted in alternating order")
    return result


def reuse_slots(edges, previous):
    """Only reorder within layers whose edges never share a scanline."""
    layers, masks = [], []
    for edge in edges:
        _, top, _, end = edge
        rows = (1 << (end & ~WHITE)) - (1 << top)
        index = len(layers)
        while index and not masks[index - 1] & rows:
            index -= 1
        if index == len(layers):
            layers.append([])
            masks.append(0)
        masks[index] |= rows
        layers[index].append(edge)

    result = []
    for group in layers:
        if len(group) == 1 or len(result) >= len(previous):
            result.extend(group)
            continue
        # Keep the last frame's scale, rotation and fill where possible.
        # All assignments are baked, so playback and arbitrary seeks cost the same.
        old = previous[len(result):len(result) + len(group)]
        order = [None] * len(group)
        # Subtracting top from the packed end keeps the fill bit intact.
        for key in (lambda e: e,
                    lambda e: (e[3] - e[1], e[2] - e[0]),
                    lambda e: e[3] - e[1],
                    lambda e: (e[3] & ~WHITE) - e[1],
                    lambda e: e[2] - e[0],
                    lambda e: e[3] & WHITE):
            if not group:
                break
            slots = {}
            for j, edge in enumerate(old):
                if order[j] is None:
                    slots.setdefault(key(edge), []).append(j)
            unplaced = []
            for edge in group:
                available = slots.get(key(edge))
                if available:
                    order[available.pop()] = edge
                else:
                    unplaced.append(edge)
            group = unplaced
        rest = iter(group)
        result.extend(e if e is not None else next(rest) for e in order)
    return result


def trace(gray):
    mask = cv2.compare(gray, 127, cv2.CMP_GT)
    rings, _ = cv2.findContours(mask, cv2.RETR_LIST, cv2.CHAIN_APPROX_NONE)
    if not rings:
        return []
    # A contour pixel is the last white pixel, not the geometric boundary.
    # Recover the half-luminance crossing along the local image gradient.
    xy = np.concatenate(rings).reshape(-1, 2)
    x, y = xy.T
    l, r = np.maximum(x - 1, 0), np.minimum(x + 1, WIDTH - 1)
    t, b = np.maximum(y - 1, 0), np.minimum(y + 1, HEIGHT - 1)
    dx = (gray[y, r].astype('f') - gray[y, l]) * .5
    dy = (gray[b, x].astype('f') - gray[t, x]) * .5
    amount = (gray[y, x] - np.float32(127.5)) / np.maximum(dx * dx + dy * dy, 1)
    px = x + .5 - np.clip(dx * amount, -1, 1)
    py = y + .5 - np.clip(dy * amount, -1, 1)
    px[x == 0], px[x == WIDTH - 1] = 0, WIDTH
    py[y == 0], py[y == HEIGHT - 1] = 0, HEIGHT
    refined = np.column_stack((px, py)).astype('f')
    return np.split(refined, np.cumsum([len(r) for r in rings[:-1]]))


def outline(contours, tolerance, capacity):
    # Simplify locally by triangle area when a shot has too many edges.
    # Keep a linked ring per contour, so only a removed vertex's immediate
    # neighbours need a new score. Holes compete for the same pixel budget.
    points, prev, nxt = [], [], []
    for contour in contours:
        curve = cv2.approxPolyDP(contour, tolerance, True).reshape(-1, 2)
        curve = np.rint(curve * (X_SCALE, 1)).astype(int).tolist()
        if len(curve) < 3:
            continue
        first = len(points)
        points.extend(curve)
        last = len(points) - 1
        prev.extend([last, *range(first, last)])
        nxt.extend([*range(first + 1, last + 1), first])

    def draws(a, b):
        x, y = points[a]
        u, v = points[b]
        return int(y != v and not (x == u == WIDTH * X_SCALE))

    def cost(i):
        a, b = prev[i], nxt[i]
        x, y = points[i]
        u, v = points[a]
        s, t = points[b]
        return abs((x - u) * (t - v) - (y - v) * (s - u)), i, a, b

    used = sum(draws(i, j) for i, j in enumerate(nxt))
    if used > capacity:
        heap = [cost(i) for i in range(len(points))]
        heapq.heapify(heap)
        while used > capacity:
            _, i, a, b = heapq.heappop(heap)
            if prev[i] != a or nxt[i] != b:
                continue  # This neighbourhood has already changed.
            used -= draws(a, i) + draws(i, b)
            nxt[i] = prev[i] = -1
            if nxt[b] == a:
                used -= draws(b, a)
                nxt[a] = prev[a] = nxt[b] = prev[b] = -1
            else:
                nxt[a], prev[b] = b, a
                used += draws(a, b)
                heapq.heappush(heap, cost(a))
                heapq.heappush(heap, cost(b))

    # RETR_LIST winds holes in the opposite direction. Downward boundaries
    # switch to white, upward boundaries restore black.
    edges = []
    for i, j in enumerate(nxt):
        if j < 0 or not draws(i, j):
            continue
        x, y = points[i]
        u, v = points[j]
        edges.append((y, v, x, u, WHITE) if v > y else (v, y, u, x, 0))
    return edges


def contours_for(frame):
    # Filter compression noise before locating the half-luminance contour.
    gray = cv2.GaussianBlur(frame, (5, 5), .62)
    gray = cv2.resize(gray, (WIDTH, HEIGHT), interpolation=cv2.INTER_CUBIC)
    return trace(gray)


def encode(contours, capacity):
    # A chord can fold a very narrow tip over a neighbour. Refit that frame
    # instead of painting a non-alternating span or dropping the whole frame.
    for tolerance in (1.05, .85, 1.25, .65, 1.5, 2, 3, 4, 6, 8, 10, 13, 16, 20, 25, 32, 48, 64):
        try:
            return order_edges(outline(contours, tolerance, capacity))
        except ContourCrossing:
            continue
    raise ContourCrossing(f"Cannot encode frame within {capacity} edges")


def bake(source, dest):
    ffmpeg = ['ffmpeg', '-nostdin', '-v', 'error', '-i', str(source)]
    # Mono CBR Opus, one independent network packet per 20 ms, no Ogg framing.
    audio = subprocess.check_output(ffmpeg + [
        '-map', '0:a:0', '-ac', '1', '-ar', '48000', '-c:a', 'libopus',
        '-b:a', '80k', '-frame_duration', '20', '-vbr', 'off', '-f', 'data', '-'])
    if not audio or len(audio) % 200:
        raise ValueError("Expected 200-byte Opus packets")
    video = ffmpeg + ['-map', '0:v:0', '-vf', 'fps=30,scale=480:360:flags=area,format=gray',
                      '-f', 'rawvideo', '-']
    frames = 0
    streams = [io.BytesIO() for _ in TRACKS]
    counts = [0] * len(TRACKS)
    previous = [[] for _ in TRACKS]
    with dest.open('wb') as out, subprocess.Popen(video, stdout=subprocess.PIPE) as proc:
        out.write(struct.pack('<4sI', b'DKV4', len(audio)))
        out.write(audio)
        out.write(struct.pack('<H', len(TRACKS)))
        while raw := proc.stdout.read(480 * 360):
            frame = np.frombuffer(raw, dtype=np.uint8).reshape(360, 480)
            contours = contours_for(frame)
            for i, (_, capacity, fps) in enumerate(TRACKS):
                if counts[i] * 30 // fps != frames:
                    continue
                # Refit closed contours independently. Truncating the original
                # draw list would leave unpaired boundaries across the screen.
                try:
                    edges = reuse_slots(encode(contours, capacity), previous[i])
                except ContourCrossing as error:
                    raise ValueError(f"Frame {frames}: {error}") from error
                previous[i] = edges
                streams[i].write(struct.pack('<H', len(edges)))
                streams[i].write(np.asarray(edges, dtype='<u2').tobytes())
                counts[i] += 1
            frames += 1
        if proc.wait() or not frames:
            raise ValueError("Video decode failed")
        for spec, count, stream in zip(TRACKS, counts, streams):
            out.write(struct.pack('<HHHI', *spec, count))
            out.write(stream.getbuffer())
    print(f"{counts} frames per track, {len(audio) // 200} shared audio packets")


if __name__ == '__main__':
    cv2.setNumThreads(1)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('movie', type=Path)
    args = parser.parse_args()
    target = Path(__file__).with_name('movie.dkv')
    temporary = target.with_suffix('.tmp.dkv')
    bake(args.movie, temporary)
    temporary.replace(target)
