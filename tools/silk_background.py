"""Silk ribbon background: white translucent ribbon of many strands that twists and folds,
sparkle cluster at its left end, slow dust, soft grey floor. Seamless loop of T seconds."""
import numpy as np, cv2, sys

W, H = 1920, 1080
GAIN = 0.185
CROSS_T = 1.2
CROSS_K = 0.95
import os as _os
_lut = _os.path.join(_os.path.dirname(_os.path.abspath(__file__)), 'tone_lut.npy')
TONE_LUT = np.load(_lut) if _os.path.exists(_lut) else None
RIBBON_ONLY = False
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
    along = (1.30 - 0.60 * xn) * (0.75 + 0.25 * np.cos(TAU * xn * 0.7 - p))
    widthscale = 1.22 * (1.5 - 0.8 * xn ** 0.7)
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
    v = 0.22 * fine + 0.13 * mid + 0.06 * body * (1.6 - xn)[None, :] + 0.008 * halo
    # overlaps and folds light up like the reference (its p99/p99.9 highlights are ~88/119)
    v = v + CROSS_K * np.maximum(v - CROSS_T, 0) + 3.0 * np.maximum(v - 2.2, 0) ** 2
    return v, c, LOWER[0]


# ---------------- particles ----------------
# Every particle lives for T/k seconds (k an integer per particle) so the whole thing loops;
# each life it is re-born at a new (hashed) spot.
# Measured from the reference (black section): ~110 visible dots per frame - about 48 in the left
# 300 px, 36 across the middle, 28 on the right; they ride with the sheet and hardly drift
# (median 0 px/s, +-4 px/s sideways, +-9 px/s vertically) and twinkle: brightness pulses at
# 1-2.5 Hz, each flash ~0.3 s. Dots are soft (Gaussian sigma ~1.35 px); near the left end some are
# out of focus (bigger, dimmer). Brightness p10/p50/p90/p99 = 35/88/165/229.
def make_twinklers(n, seed, xdist, fracdist):
    r = np.random.default_rng(seed)
    p = dict(n=n)
    p['x'] = xdist(r, n)
    p['frac'] = fracdist(r, n)
    p['vx'] = r.normal(0, 4, n)
    p['vy'] = r.normal(0, 9, n)
    # twinkle: integer cycles per loop so the video loops
    p['k1'] = r.integers(22, 75, n)
    p['k2'] = r.integers(3, 9, n)          # slow swell of each dot's strength
    p['ph1'] = r.uniform(0, TAU, n)
    p['ph2'] = r.uniform(0, TAU, n)
    p['amp'] = np.clip(r.lognormal(np.log(84), 0.8, n), 18, 300)
    p['gamma'] = np.where(r.uniform(0, 1, n) < 0.18, r.uniform(0.25, 0.6, n), r.uniform(0.9, 2.2, n))   # some glow steadily
    return p


LEFT = make_twinklers(330, 21, lambda r, n: 310 * r.uniform(0, 1, n) ** 1.95 - 6,
                      lambda r, n: np.clip(r.normal(0.0, 0.55, n), -1.4, 1.4))
MIDP = make_twinklers(136, 22, lambda r, n: r.uniform(300, 900, n),
                      lambda r, n: np.where(r.uniform(0, 1, n) < 0.7, r.uniform(-1.6, 0.9, n), r.uniform(-2.4, 1.8, n)))
RIGHTP = make_twinklers(104, 23, lambda r, n: r.uniform(900, W + 10, n),
                        lambda r, n: np.where(r.uniform(0, 1, n) < 0.7, r.uniform(-1.6, 0.9, n), r.uniform(-2.4, 1.8, n)))
# depth: some of the left-end dots are close to the camera (out of focus)
_r = np.random.default_rng(29)
LEFT['wedge'] = True
LEFT['frac_u'] = np.where(_r.uniform(0, 1, LEFT['n']) < 0.7, _r.uniform(-1.6, 0.9, LEFT['n']), _r.uniform(-2.4, 1.8, LEFT['n']))
LEFT['depth'] = np.where(_r.uniform(0, 1, LEFT['n']) < 0.6 * np.exp(-np.clip(LEFT['x'], 0, None) / 75),   # out-of-focus only at the very edge
 np.where(_r.uniform(0, 1, LEFT['n']) < 0.35, 2, 1), 0)
LEFT['amp'] = LEFT['amp'] * 0.6 * (1 + 1.2 * np.exp(-np.clip(LEFT['x'], 0, None) / 170) + 0.6 * np.exp(-((LEFT['x'] - 230) / 90) ** 2))
MIDP['amp'] = MIDP['amp'] * 1.05
RIGHTP['amp'] = RIGHTP['amp'] * 1.22
DUST = make_twinklers(60, 24, lambda r, n: r.uniform(0, W, n), lambda r, n: r.uniform(-4.5, 4.5, n))
DUST['k1'] = np.random.default_rng(25).integers(8, 30, DUST['n'])
DUST['amp'] = DUST['amp'] * 0.45


def splat(buf, px, py, val):
    x0 = np.floor(px).astype(int); y0 = np.floor(py).astype(int)
    fx = px - x0; fy = py - y0
    for dx, dy, wgt in ((0, 0, (1 - fx) * (1 - fy)), (1, 0, fx * (1 - fy)), (0, 1, (1 - fx) * fy), (1, 1, fx * fy)):
        xx = x0 + dx; yy = y0 + dy
        ok = (xx >= 0) & (xx < W) & (yy >= 0) & (yy < H)
        np.add.at(buf, (yy[ok], xx[ok]), (val * wgt)[ok])


def twinkle_pos(ps, t, c, lower):
    p = TAU * t / T
    # drift: a slow periodic wander around the anchor (keeps the loop)
    px = ps['x'] + ps['vx'] * (T / TAU) * 0.25 * np.sin(p + ps['ph2'])
    xi = np.clip(px, 0, W - 1).astype(int)
    half = np.maximum(lower[xi] - c[xi], 30)
    if ps.get('wedge'):
        # left end: centred on the lower half of the sheet, a wedge ~150 px tall at the screen
        # edge; from ~200 px on, spread evenly over the whole sheet like the reference
        mid = c[xi] - 38                        # the reference's left cluster sits on the sheet's centre/upper part
        spread = 75 * np.clip(1 - px / 420, 0, 1) + 24
        wedge = mid + ps['frac'] * spread
        even = c[xi] + 12 + ps['frac_u'] * half * 1.1
        wgt = np.clip(1 - px / 220, 0, 1)
        py = wgt * wedge + (1 - wgt) * even
    else:
        py = c[xi] + 12 + ps['frac'] * half
    py = py + ps['vy'] * (T / TAU) * 0.12 * np.sin(2 * p + ps['ph1'])
    pulse = np.maximum(0, np.sin(ps['k1'] * p + ps['ph1'])) ** ps['gamma']
    swell = 0.55 + 0.45 * np.sin(ps['k2'] * p + ps['ph2'])
    return px, py, ps['amp'] * pulse * swell


def particles(t, c, lower):
    small = np.zeros((H, W), np.float32)
    med = np.zeros((H, W), np.float32)
    big = np.zeros((H, W), np.float32)
    for ps in (LEFT, MIDP, RIGHTP):
        px, py, val = twinkle_pos(ps, t, c, lower)
        if 'depth' in ps:
            d = ps['depth']
            splat(small, px[d == 0], py[d == 0], val[d == 0])
            splat(med, px[d == 1], py[d == 1], val[d == 1])
            splat(big, px[d == 2], py[d == 2], val[d == 2] * 0.8)
        else:
            splat(small, px, py, val)
    px, py, val = twinkle_pos(DUST, t, c, lower)
    splat(small, px, py, val)
    # a Gaussian splat peaks at val / (2 pi sigma^2): scale so 'amp' is the dot's peak brightness
    out = cv2.GaussianBlur(small, (0, 0), 1.35) * (TAU * 1.35 ** 2)
    out += cv2.GaussianBlur(med, (0, 0), 2.6) * (TAU * 2.6 ** 2) * 0.85
    out += cv2.GaussianBlur(big, (0, 0), 5.0) * (TAU * 5.0 ** 2) * 0.5
    return out / 255.0


# ---------------- floor ----------------
yy = (np.arange(H, dtype=np.float32) / H)[:, None]
# smoky unevenness in the glow at the ribbon's left end
MOTTLE = (0.6 + 0.8 * cv2.GaussianBlur(np.random.default_rng(3).uniform(0, 1, (H, W)).astype(np.float32), (0, 0), 14) * 0 +
          cv2.resize(cv2.GaussianBlur(np.random.default_rng(3).uniform(0, 1, (H // 8, W // 8)).astype(np.float32), (0, 0), 1.6), (W, H)) * 0.9)
ROWS = np.arange(H, dtype=np.float32)[:, None]


def floor_glow(t):
    """Soft surface at the bottom (measured from the reference): its top edge sits near row 650
    at the left edge and ~870 elsewhere, rolling gently; it brightens downwards to ~34 (left) /
    22-28 (elsewhere) with a soft, slowly flowing smoky texture."""
    p = TAU * t / T
    top = (852 - 250 * np.exp(-xs / 270.0)
           + 16 * np.sin(TAU * 0.55 * xn + p + 0.8) + 9 * np.sin(TAU * 1.3 * xn - 2 * p + 2.0)
           + 14 * np.exp(-xs / 300.0) * np.sin(p + 0.4))
    slope = (0.118 - 0.03 * np.exp(-xs / 270.0)) * (1 + 0.14 * np.clip((xs - 700) / 600.0, 0, 1)) * (1 + 0.10 * np.sin(TAU * 0.8 * xn - p + 1.1))
    d = np.clip(ROWS - top[None, :], 0, None)
    soft = np.clip(d / 60.0, 0, 1)
    lin = d * slope[None, :] * soft * soft * (3 - 2 * soft)              # soft start, then a straight ramp
    tex = 1 + 0.08 * np.sin(TAU * (2.1 * xn[None, :] + 0.9 * ROWS / H) + p) \
            + 0.06 * np.sin(TAU * (3.3 * xn[None, :] - 1.4 * ROWS / H) - 2 * p + 1.3) \
            + 0.05 * np.sin(TAU * (1.2 * xn[None, :] + 2.2 * ROWS / H) + 3 * p + 2.6)
    return (lin * tex).astype(np.float32)


def frame(i):
    t = i / FPS
    rib, c, lower = ribbon(t)
    # soft light pooled in the sheet at its left end
    glow = 0.5 * np.exp(-(xs[None, :] / 260.0) ** 2 - ((np.arange(H)[:, None] - lower[0] + 40) / 150.0) ** 2) * MOTTLE
    val = rib + glow.astype(np.float32)
    img = 255 * (1 - np.exp(-val * GAIN))
    if TONE_LUT is not None:                     # tone curve fitted to the reference's ribbon brightness
        img = np.interp(img, TONE_LUT[0], TONE_LUT[1]).astype(np.float32)
    if RIBBON_ONLY:
        return img
    pts = particles(t, c, lower) * 255
    img = img + pts * (1 - img / 300)            # glints sit on top of the sheet (screen-like)
    img = img + floor_glow(t)
    img += np.random.default_rng(i).uniform(-1.0, 1.0, (H, W)).astype(np.float32)  # dither (no banding)
    g = np.clip(img, 0, 255)
    # very slight warm-neutral tint like the reference
    out = np.stack([g, g, g], -1)                 # neutral grey, like the reference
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
