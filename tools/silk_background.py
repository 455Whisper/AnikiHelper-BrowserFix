"""Silk ribbon background: white translucent ribbon of many strands that twists and folds,
sparkle cluster at its left end, slow dust, soft grey floor. Seamless loop of T seconds."""
import numpy as np, cv2, sys

W, H = 1920, 1080
GAIN = 0.185
T = 40.0          # loop length (s): one full sway, like the reference
FPS = 60
TAU = 2 * np.pi
rng = np.random.default_rng(7)

xs = np.arange(W, dtype=np.float32)
xn = xs / W

# ---------------- ribbon ----------------
SHEETS = [
    # (strands, half-width px, bend, twist speed, twist freq, phase, brightness)
    (420, 105.0, 40.0, 1, 0.42, 0.0, 0.42),
    (300, 80.0, 30.0, -1, 0.58, 1.9, 0.34),
    (220, 60.0, 22.0, 2, 0.33, 3.7, 0.28),
]
STRAND_JITTER = [rng.normal(0, 1, n).astype(np.float32) for n, *_ in SHEETS]
STRAND_PHASE = [rng.uniform(0, TAU, n).astype(np.float32) for n, *_ in SHEETS]
# satin streaks: smooth brightness bands across the sheet that drift and change along its length
STREAKS = [[(rng.uniform(1.2, 4.5), rng.uniform(0, TAU), rng.uniform(-2.2, 2.2), int(rng.integers(-2, 3)), rng.uniform(0.5, 1.0))
            for _ in range(4)] for _ in SHEETS]
# a few loose threads that wander further from the sheet
STRAND_LOOSE = [np.where(rng.uniform(0, 1, n) < 0.04, rng.uniform(4, 8, n), 0.8).astype(np.float32) for n, *_ in SHEETS]


def centerline(t):
    p = TAU * t / T
    c = (H * 0.46
         + 42 * np.sin(TAU * 0.34 * xn + p + 0.6)
         + 12 * np.sin(TAU * 0.70 * xn - 2 * p + 2.1)
         + 230 * (xn - 0.35) * np.sin(p + 1.3)         # tilt: rises right, then falls right
         + 4 * np.sin(TAU * 1.2 * xn + 3 * p + 0.4))
    return c.astype(np.float32)


def ribbon(t):
    acc = np.zeros(H * W, np.float32)
    c = centerline(t)
    p = TAU * t / T
    # brighter, thicker at the left end; fades a little to the right
    along = (1.45 - 0.75 * xn) * (0.75 + 0.25 * np.cos(TAU * xn * 0.7 - p))
    widthscale = 1.6 - 1.15 * xn ** 0.7
    cols = np.arange(W)
    for si, (n, hw, bend, ts, tf, ph, bright) in enumerate(SHEETS):
        theta = (TAU * tf * xn + ts * p + ph
                 + 0.6 * np.sin(TAU * 0.4 * xn + 2 * p + ph))
        ct, st = np.cos(theta), np.sin(theta)
        sheet_off = 16 * np.sin(TAU * 0.5 * xn + (si + 1) * p + ph) + (si - 1) * 6
        v = np.linspace(-1, 1, n, dtype=np.float32)
        jit = STRAND_JITTER[si]
        sph = STRAND_PHASE[si]
        X = (hw * widthscale)[None, :] * v[:, None]                     # across the ribbon
        Z = bend * (v[:, None] ** 2 - 1 / 3) * widthscale[None, :]      # curved cross-section
        y = c[None, :] + sheet_off[None, :] + X * ct[None, :] - Z * st[None, :]
        # fine fibres: tiny per-strand ripples
        y += STRAND_LOOSE[si][:, None] * jit[:, None] * np.sin(TAU * 1.1 * xn[None, :] + sph[:, None] + p)
        # sheen: faces turned toward the viewer are a touch brighter
        rim = 0.55 + 2.6 * np.abs(v[:, None]) ** 6     # dark inside the fold, bright silk edges
        nz = np.zeros((n, W), np.float32)
        amp = 0.0
        for f, phs, gx, sp, a in STREAKS[si]:
            nz += a * np.sin(TAU * f * (v[:, None] + 1) / 2 + phs + TAU * gx * xn[None, :] + sp * p)
            amp += a
        streak = np.clip(0.5 + 0.5 * nz / (0.6 * amp), 0, 1) ** 1.3 * 1.7 + 0.18   # glossy satin bands, see-through gaps
        w = bright * along[None, :] * (0.45 + 0.55 * np.abs(ct)[None, :]) * rim * streak
        y0 = np.floor(y).astype(np.int32)
        f = (y - y0).astype(np.float32)
        ok = (y0 >= 0) & (y0 < H - 1)
        idx = (y0 * W + cols[None, :])[ok]
        acc += np.bincount(idx, (w * (1 - f))[ok], H * W).astype(np.float32)
        acc += np.bincount(idx + W, (w * f)[ok], H * W).astype(np.float32)
    acc = acc.reshape(H, W)
    fine = cv2.GaussianBlur(acc, (0, 0), 1.9)     # glossy bands: bright core, soft edge
    mid = cv2.GaussianBlur(acc, (0, 0), 6.0)
    body = cv2.GaussianBlur(acc, (0, 0), 14.0)
    small = cv2.resize(acc, (W // 4, H // 4), interpolation=cv2.INTER_AREA)
    halo = cv2.resize(cv2.GaussianBlur(small, (0, 0), 7.0), (W, H), interpolation=cv2.INTER_LINEAR) * 16
    return 0.26 * fine + 0.10 * mid + 0.04 * body * (1.6 - xn)[None, :] + 0.008 * halo, c


# ---------------- particles ----------------
def make_particles(n, life_div, k_positions):
    return dict(
        phase=rng.uniform(0, 1, n), life=T / life_div,
        pos=rng.uniform(0, 1, (k_positions, n, 2)), k=k_positions,
        size=rng.uniform(0.6, 1.6, n), bright=rng.uniform(0.3, 1.0, n),
        tw=rng.uniform(0, TAU, n), twf=rng.integers(3, 9, n))


SPARK = make_particles(240, 6, 6)   # cluster on the left end of the ribbon
DUST = make_particles(140, 4, 4)    # sparse dust everywhere


def splat(buf, px, py, val):
    x0 = np.floor(px).astype(int); y0 = np.floor(py).astype(int)
    fx = px - x0; fy = py - y0
    for dx, dy, wgt in ((0, 0, (1 - fx) * (1 - fy)), (1, 0, fx * (1 - fy)), (0, 1, (1 - fx) * fy), (1, 1, fx * fy)):
        xx = x0 + dx; yy = y0 + dy
        ok = (xx >= 0) & (xx < W) & (yy >= 0) & (yy < H)
        np.add.at(buf, (yy[ok], xx[ok]), (val * wgt)[ok])


def particles(t, c):
    buf = np.zeros((H, W), np.float32)
    bigbuf = np.zeros((H, W), np.float32)
    p = TAU * t / T
    # sparkles: born near the left end inside the sheet, drift right and up a little, twinkle
    s = SPARK
    a = (t / s['life'] + s['phase']) % 1.0
    cyc = np.floor(t / s['life'] + s['phase']).astype(int) % s['k']
    base = s['pos'][cyc, np.arange(len(a))]
    px = (base[:, 0] ** 4.0) * 520 + a * 90 - 25
    pxc = np.clip(px, 0, W - 1).astype(int)
    py = c[pxc] + 50 + (base[:, 1] - 0.5) * 120 * (1.2 - px / 900) - a * 15
    env = np.sin(np.pi * a) ** 1.5
    tw = 0.55 + 0.45 * np.sin(s['twf'] * p + s['tw'])
    val = 52.0 * s['bright'] * env * tw * (1.25 - np.clip(px / 450, 0, 1))
    big = (s['size'] > 1.1) & (px < 260)                     # some sparkles are soft round glints
    splat(buf, px[~big], py[~big], val[~big])
    splat(bigbuf, px[big], py[big], val[big] * 2.4)
    # dust: anywhere above the floor, slow drift, gentle fade
    d = DUST
    a = (t / d['life'] + d['phase']) % 1.0
    cyc = np.floor(t / d['life'] + d['phase']).astype(int) % d['k']
    base = d['pos'][cyc, np.arange(len(a))]
    px = base[:, 0] * W + a * 60
    py = 120 + base[:, 1] * 760 - a * 40
    val = 14.0 * d['bright'] * np.sin(np.pi * a) ** 2 * (0.6 + 0.4 * np.sin(d['twf'] * p + d['tw']))
    splat(buf, px, py, val)
    return (cv2.GaussianBlur(buf, (0, 0), 1.1) * 1.1 + cv2.GaussianBlur(buf, (0, 0), 3.0) * 0.5 +
            cv2.GaussianBlur(bigbuf, (0, 0), 2.6) * 0.9 + cv2.GaussianBlur(bigbuf, (0, 0), 6.0) * 0.4)


# ---------------- floor ----------------
yy = (np.arange(H, dtype=np.float32) / H)[:, None]
# smoky unevenness in the glow at the ribbon's left end
MOTTLE = (0.6 + 0.8 * cv2.GaussianBlur(np.random.default_rng(3).uniform(0, 1, (H, W)).astype(np.float32), (0, 0), 14) * 0 +
          cv2.resize(cv2.GaussianBlur(np.random.default_rng(3).uniform(0, 1, (H // 8, W // 8)).astype(np.float32), (0, 0), 1.6), (W, H)) * 0.9)
FLOOR = (np.clip((yy - 0.66) / 0.34, 0, 1) ** 1.5 * 24.0 * (1.0 - 0.25 * np.abs(xn[None, :] - 0.45))).astype(np.float32)


def frame(i):
    t = i / FPS
    rib, c = ribbon(t)
    # soft light pooled in the sheet at its left end
    glow = 2.6 * np.exp(-(xs[None, :] / 190.0) ** 2 - ((np.arange(H)[:, None] - c[0] - 50) / 65.0) ** 2) * MOTTLE
    val = rib + glow.astype(np.float32) + particles(t, c)
    img = 255 * (1 - np.exp(-val * GAIN))
    img = img + FLOOR
    img += np.random.default_rng(i).uniform(-0.6, 0.6, (H, W)).astype(np.float32)  # dither (no banding)
    g = np.clip(img, 0, 255)
    # very slight warm-neutral tint like the reference
    out = np.stack([g * 0.985, g, g * 1.0], -1)
    return np.clip(out + 0.5, 0, 255).astype(np.uint8)


if __name__ == '__main__':
    mode = sys.argv[1]
    if mode == 'stills':
        for tt in map(float, sys.argv[2:]):
            cv2.imwrite(f'/home/claude/bgvid/out_{tt:g}.png', frame(int(tt * FPS)))
    elif mode == 'raw':
        a, b = int(sys.argv[2]), int(sys.argv[3])
        for i in range(a, b):
            sys.stdout.buffer.write(frame(i).tobytes())
