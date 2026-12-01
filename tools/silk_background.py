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
    (420, 105.0, 40.0, 1, 0.24, 0.0, 0.42),
    (300, 80.0, 30.0, -1, 0.32, 1.9, 0.34),
    (220, 60.0, 22.0, 2, 0.19, 3.7, 0.28),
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
    c = (H * 0.45
         + 115 * np.sin(TAU * 0.45 * xn + p + 0.6)      # big arches, like the reference
         + 38 * np.sin(TAU * 0.90 * xn - 2 * p + 2.1)
         + 120 * (xn - 0.4) * np.sin(p + 1.3)           # tilt: rises right, then falls right
         + 6 * np.sin(TAU * 1.3 * xn + 3 * p + 0.4))
    return c.astype(np.float32)


LOWER = [None]


def ribbon(t):
    acc = np.zeros(H * W, np.float32)
    c = centerline(t)
    p = TAU * t / T
    # brighter, thicker at the left end; fades a little to the right
    along = (1.45 - 0.75 * xn) * (0.75 + 0.25 * np.cos(TAU * xn * 0.7 - p))
    widthscale = 1.5 - 0.8 * xn ** 0.7
    cols = np.arange(W)
    for si, (n, hw, bend, ts, tf, ph, bright) in enumerate(SHEETS):
        theta = (TAU * tf * xn + ts * p + ph
                 + 0.6 * np.sin(TAU * 0.4 * xn + 2 * p + ph))
        ct, st = np.cos(theta), np.sin(theta)
        sheet_off = 9 * np.sin(TAU * 0.5 * xn + (si + 1) * p + ph) + (si - 1) * 4
        v = np.linspace(-1, 1, n, dtype=np.float32)
        jit = STRAND_JITTER[si]
        sph = STRAND_PHASE[si]
        X = (hw * widthscale)[None, :] * v[:, None]                     # across the ribbon
        Z = bend * (v[:, None] ** 2 - 1 / 3) * widthscale[None, :]      # curved cross-section
        y = c[None, :] + sheet_off[None, :] + X * ct[None, :] - Z * st[None, :]
        if si == 0:
            LOWER[0] = np.percentile(y, 82, axis=0).astype(np.float32)   # the sheet's visible lower edge (ignores stray strands)
        # fine fibres: tiny per-strand ripples
        y += STRAND_LOOSE[si][:, None] * jit[:, None] * np.sin(TAU * 1.1 * xn[None, :] + sph[:, None] + p)
        # sheen: faces turned toward the viewer are a touch brighter
        rim = 0.55 + 2.6 * np.abs(v[:, None]) ** 6 * np.where(v[:, None] > 0, 1.0, 0.4)   # bright lower edge, soft top
        nz = np.zeros((n, W), np.float32)
        amp = 0.0
        for f, phs, gx, sp, a in STREAKS[si]:
            nz += a * np.sin(TAU * f * (v[:, None] + 1) / 2 + phs + TAU * gx * xn[None, :] + sp * p)
            amp += a
        streak = np.clip(0.5 + 0.5 * nz / (0.6 * amp), 0, 1) ** 1.1 * 1.35 + 0.35   # glossy satin bands, see-through gaps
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
    return 0.22 * fine + 0.13 * mid + 0.06 * body * (1.6 - xn)[None, :] + 0.008 * halo, c, LOWER[0]


# ---------------- particles ----------------
# Every particle lives for T/k seconds (k an integer per particle) so the whole thing loops;
# each life it is re-born at a new (hashed) spot.
def hash01(*a):
    acc = 0.0
    for x, m in zip(a, (12.9898, 78.233, 37.719, 4.581)):
        acc = acc + np.asarray(x, np.float64) * m
    v = np.sin(acc) * 43758.5453
    v = v - np.floor(v)
    v = np.sin(v * 91.3458 + acc * 0.0137) * 24634.6345   # second round: no visible patterns
    return v - np.floor(v)


def make_set(n, kmin, kmax, seed):
    r = np.random.default_rng(seed)
    return dict(n=n, k=r.integers(kmin, kmax + 1, n), phase=r.uniform(0, 1, n), id=np.arange(n) + seed * 10000)


STREAM = make_set(520, 26, 60, 11)   # the glittering stream at the ribbon's left end (0.7-1.5 s lives)
EDGE = make_set(160, 14, 30, 12)     # sparse glints riding the ribbon's bright lower edge
BOKEH = make_set(46, 10, 24, 13)     # out-of-focus discs near the left end
DUST = make_set(110, 3, 6, 14)       # slow floating dust (7-13 s lives)
SHEET = make_set(150, 12, 26, 15)    # sprinkle over the whole sheet, mostly its left half


def life_state(ps, t):
    life = T / ps['k']
    u = t / life + ps['phase']
    cyc = np.floor(u)
    a = u - cyc
    cyc = np.mod(cyc, ps['k'])
    return a, cyc, life


def disc_kernel(r):
    k = int(np.ceil(r + 1.5))
    yy_, xx_ = np.mgrid[-k:k + 1, -k:k + 1]
    d = np.sqrt(xx_ ** 2 + yy_ ** 2)
    ker = np.clip(r + 0.5 - d, 0, 1).astype(np.float32)
    ker *= (0.75 + 0.25 * (d / max(r, 1)))          # slightly brighter rim, like a lens disc
    return ker / ker.sum() * (np.pi * r * r) ** 0.35


DISC_S, DISC_L = disc_kernel(3.0), disc_kernel(5.5)


def splat(buf, px, py, val):
    x0 = np.floor(px).astype(int); y0 = np.floor(py).astype(int)
    fx = px - x0; fy = py - y0
    for dx, dy, wgt in ((0, 0, (1 - fx) * (1 - fy)), (1, 0, fx * (1 - fy)), (0, 1, (1 - fx) * fy), (1, 1, fx * fy)):
        xx = x0 + dx; yy = y0 + dy
        ok = (xx >= 0) & (xx < W) & (yy >= 0) & (yy < H)
        np.add.at(buf, (yy[ok], xx[ok]), (val * wgt)[ok])


def particles(t, c, lower):
    sharp = np.zeros((H, W), np.float32)
    discs_s = np.zeros((H, W), np.float32)
    discs_l = np.zeros((H, W), np.float32)
    soft = np.zeros((H, W), np.float32)

    def on_ribbon(px, frac):
        """y on the sheet at x: frac 0 = centre line, 1 = bright lower edge."""
        xi = np.clip(px, 0, W - 1).astype(int)
        return c[xi] + frac * (lower[xi] - c[xi])

    # stream: born near the left edge, dense, flows right/up along the sheet, quick twinkle
    a, cyc, life = life_state(STREAM, t)
    i = STREAM['id']
    x0 = -30 + 260 * hash01(i, cyc, 1) ** 2.6
    speed = 70 + 90 * hash01(i, cyc, 2)
    px = x0 + a * life * speed
    frac = 0.45 + 0.75 * hash01(i, cyc, 3) ** 0.7 + 0.2 * (hash01(i, cyc, 4) - 0.5)
    py = on_ribbon(px, frac) + (hash01(i, cyc, 5) - 0.5) * 45 * np.clip(1 - px / 500, 0.2, 1) - a * 10
    env = np.sin(np.pi * a) ** 0.8
    tw = 0.55 + 0.45 * np.sin(TAU * (6 + 10 * hash01(i, cyc, 6)) * a * life + TAU * hash01(i, cyc, 7))
    val = (380 + 1400 * hash01(i, cyc, 8) ** 2) * env * tw * np.exp(-np.clip(px, 0, None) / 230)
    splat(sharp, px, py, val)

    # edge riders: sparse glints along the bright lower edge, whole width
    a, cyc, life = life_state(EDGE, t)
    i = EDGE['id']
    px = W * hash01(i, cyc, 1) ** 1.3 + a * life * 40
    py = on_ribbon(px, 0.85 + 0.3 * hash01(i, cyc, 2)) + (hash01(i, cyc, 3) - 0.5) * 18
    val = (150 + 330 * hash01(i, cyc, 4)) * np.sin(np.pi * a) ** 1.2
    splat(sharp, px, py, val)

    # sprinkle over the sheet surface (top to bottom), thinning to the right
    a, cyc, life = life_state(SHEET, t)
    i = SHEET['id']
    px = 900 * hash01(i, cyc, 1) ** 1.6 + a * life * 25
    py = on_ribbon(px, -1.1 + 2.2 * hash01(i, cyc, 2))
    val = (110 + 300 * hash01(i, cyc, 4) ** 2) * np.sin(np.pi * a) ** 1.2 * np.exp(-px / 700)
    splat(sharp, px, py, val)

    # bokeh discs near the left end
    a, cyc, life = life_state(BOKEH, t)
    i = BOKEH['id']
    px = -20 + 420 * hash01(i, cyc, 1) ** 1.6 + a * life * 30
    py = on_ribbon(px, 0.6 + 0.7 * hash01(i, cyc, 2)) + (hash01(i, cyc, 3) - 0.5) * 90
    val = (380 + 760 * hash01(i, cyc, 4)) * np.sin(np.pi * a) ** 1.5
    big = hash01(i, 0, 9) > 0.6
    splat(discs_l, px[big], py[big], val[big])
    splat(discs_s, px[~big], py[~big], val[~big])

    # dust: tiny dim points and a few soft dots floating around the ribbon
    a, cyc, life = life_state(DUST, t)
    i = DUST['id']
    px = W * hash01(i, cyc, 1) + a * life * (8 + 14 * hash01(i, cyc, 2))
    py = on_ribbon(px, 0.0) + (hash01(i, cyc, 3) - 0.5) * 620 - a * life * 4
    val = (60 + 160 * hash01(i, cyc, 4)) * np.sin(np.pi * a) ** 2
    softone = hash01(i, 0, 9) > 0.75
    splat(sharp, px[~softone], py[~softone], val[~softone] * 0.8)
    splat(soft, px[softone], py[softone], val[softone] * 1.6)

    out = cv2.GaussianBlur(sharp, (0, 0), 0.9) + cv2.GaussianBlur(sharp, (0, 0), 2.4) * 0.55
    out += cv2.filter2D(discs_s, -1, DISC_S) + cv2.filter2D(discs_l, -1, DISC_L)
    out += cv2.GaussianBlur(soft, (0, 0), 2.2)
    return out / 255.0   # in display units (added after tone mapping)


# ---------------- floor ----------------
yy = (np.arange(H, dtype=np.float32) / H)[:, None]
# smoky unevenness in the glow at the ribbon's left end
MOTTLE = (0.6 + 0.8 * cv2.GaussianBlur(np.random.default_rng(3).uniform(0, 1, (H, W)).astype(np.float32), (0, 0), 14) * 0 +
          cv2.resize(cv2.GaussianBlur(np.random.default_rng(3).uniform(0, 1, (H // 8, W // 8)).astype(np.float32), (0, 0), 1.6), (W, H)) * 0.9)
FLOOR = (np.clip((yy - 0.66) / 0.34, 0, 1) ** 1.5 * 24.0 * (1.0 - 0.25 * np.abs(xn[None, :] - 0.45))).astype(np.float32)


def frame(i):
    t = i / FPS
    rib, c, lower = ribbon(t)
    # soft light pooled in the sheet at its left end
    glow = 1.5 * np.exp(-(xs[None, :] / 170.0) ** 2 - ((np.arange(H)[:, None] - lower[0] + 30) / 60.0) ** 2) * MOTTLE
    val = rib + glow.astype(np.float32)
    img = 255 * (1 - np.exp(-val * GAIN))
    pts = particles(t, c, lower) * 255
    img = img + pts * (1 - img / 300)            # glints sit on top of the sheet (screen-like)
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
