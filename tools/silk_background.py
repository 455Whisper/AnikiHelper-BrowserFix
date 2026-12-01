"""Silk ribbon background: white translucent ribbon of many strands that twists and folds,
sparkle cluster at its left end, slow dust, soft grey floor. Seamless loop of T seconds."""
import numpy as np, cv2, sys

W, H = 1920, 1080
GAIN = 0.185
GLOSS_VAR = 0.2
RIM = 0.8
FINE_SIGMA = 1.9
RIPPLE = 0.18
FILL = 0.35
LIFE_KMIN, LIFE_KMAX = 34, 86     # lives of 0.45-1.2 s
SHIM_KMIN, SHIM_KMAX = 56, 130    # shimmer 1.4-3.25 Hz
SHIM_DMIN, SHIM_DMAX = 0.22, 0.48
FADE = 0.22
import os as _os0
PARTICLES = _os0.environ.get('SILK_NOPART') is None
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
    # one wide, dim film with a curled cross-section (its folds give the crisp lines) ...
    (1400, 160.0, 80.0, 1, 0.22, 0.0, 0.42 * 420 / 1400 * 1.25),
    # ... a slimmer film riding near its lower edge, and a faint third
    (600, 62.0, 26.0, 1, 0.22, 0.7, 0.34 * 300 / 600 * 0.8),
    (300, 45.0, 18.0, 1, 0.22, 1.4, 0.28 * 220 / 300 * 0.45),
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
FILM = [None]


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
        sheet_off = 9 * np.sin(TAU * 0.5 * xn + (si + 1) * p + ph) + (0 if si == 0 else 0.45 * 160 * widthscale)
        v = np.linspace(-1, 1, n, dtype=np.float32)
        jit = STRAND_JITTER[si]
        sph = STRAND_PHASE[si]
        X = (hw * widthscale)[None, :] * v[:, None]                     # across the ribbon
        Z = bend * (v[:, None] ** 2 - 1 / 3) * widthscale[None, :]      # curved cross-section
        # gentle ripples across the film: extra soft folds like the reference
        Z = Z + RIPPLE * bend * widthscale[None, :] * np.sin(TAU * 1.3 * v[:, None] + TAU * 0.35 * xn[None, :] + (si + 1) * p + ph)
        y = c[None, :] + sheet_off[None, :] + X * ct[None, :] - Z * st[None, :]
        if si == 0:
            LOWER[0] = np.percentile(y, 82, axis=0).astype(np.float32)   # the sheet's visible lower edge (ignores stray strands)
            FILM[0] = (np.percentile(y, 2, axis=0).astype(np.float32), np.percentile(y, 98, axis=0).astype(np.float32))
        # fine fibres: tiny per-strand ripples
        # (no fibre jitter: the reference is a smooth film)
        # sheen: faces turned toward the viewer are a touch brighter
        rim = 1.0 + RIM * np.abs(v[:, None]) ** 10   # faint film edge
        nz = np.zeros((n, W), np.float32)
        amp = 0.0
        for f, phs, gx, sp, a in STREAKS[si]:
            nz += a * np.sin(TAU * f * (v[:, None] + 1) / 2 + phs + TAU * gx * xn[None, :] + sp * p)
            amp += a
        streak = 1.0 + GLOSS_VAR * (nz / amp)          # only a faint, broad sheen variation   # glossy satin bands, see-through gaps
        w = bright * along[None, :] * rim * streak   # brightness from how edge-on the film is (strand density)
        y0 = np.floor(y).astype(np.int32)
        f = (y - y0).astype(np.float32)
        ok = (y0 >= 0) & (y0 < H - 1)
        idx = (y0 * W + cols[None, :])[ok]
        acc += np.bincount(idx, (w * (1 - f))[ok], H * W).astype(np.float32)
        acc += np.bincount(idx + W, (w * f)[ok], H * W).astype(np.float32)
    acc = acc.reshape(H, W)
    fine = cv2.GaussianBlur(acc, (0, 0), FINE_SIGMA)     # glossy bands: bright core, soft edge
    mid = cv2.GaussianBlur(acc, (0, 0), 6.0)
    body = cv2.GaussianBlur(acc, (0, 0), 14.0)
    small = cv2.resize(acc, (W // 4, H // 4), interpolation=cv2.INTER_AREA)
    halo = cv2.resize(cv2.GaussianBlur(small, (0, 0), 7.0), (W, H), interpolation=cv2.INTER_LINEAR) * 16
    v = 0.22 * fine + 0.21 * mid + 0.10 * body * (1.6 - xn)[None, :] + 0.008 * halo
    # the film's own faint, even body (a see-through membrane), soft at its edges
    top, bot = FILM[0]
    rows = np.arange(H, dtype=np.float32)[:, None]
    inside = np.clip((rows - top[None, :]) / 10.0, 0, 1) * np.clip((bot[None, :] - rows) / 10.0, 0, 1)
    v = v + FILL * cv2.GaussianBlur(inside, (0, 0), 4) * along[None, :]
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
KMAX = 110   # max lives per loop (shortest life = T / KMAX)


def make_twinklers(n, seed, xdist, fracdist, kmin=LIFE_KMIN, kmax=LIFE_KMAX):
    """Each particle lives T/k seconds (k integer, so the loop is seamless): it fades in, stays
    lit with a gentle shimmer, fades out, and is re-born somewhere new for its next life."""
    r = np.random.default_rng(seed)
    p = dict(n=n, shape=(KMAX, n))
    p['x'] = xdist(r, KMAX * n).reshape(KMAX, n)          # one spot per life
    p['frac'] = fracdist(r, KMAX * n).reshape(KMAX, n)
    p['vx'] = r.normal(0, 4, (KMAX, n))
    p['vy'] = r.normal(0, 6, (KMAX, n))
    p["amp"] = np.clip(r.lognormal(np.log(53), 0.8, (KMAX, n)), 11, 230)
    p['k'] = r.integers(kmin, kmax + 1, n)
    p['ph0'] = r.uniform(0, 1, n)
    p['ks'] = r.integers(SHIM_KMIN, SHIM_KMAX + 1, n)    # shimmer frequency (cycles per loop)
    p['phs'] = r.uniform(0, TAU, n)
    p['depth_s'] = r.uniform(SHIM_DMIN, SHIM_DMAX, n)
    return p


LEFT = make_twinklers(106, 21, lambda r, n: 310 * r.uniform(0, 1, n) ** 1.95 - 6,
                      lambda r, n: np.clip(r.normal(0.0, 0.55, n), -1.4, 1.4))
MIDP = make_twinklers(59, 22, lambda r, n: r.uniform(300, 900, n),
                      lambda r, n: np.where(r.uniform(0, 1, n) < 0.88, r.uniform(-0.85, 0.8, n), r.uniform(-1.6, 1.4, n)))
RIGHTP = make_twinklers(44, 23, lambda r, n: r.uniform(900, W + 10, n),
                        lambda r, n: np.where(r.uniform(0, 1, n) < 0.88, r.uniform(-0.85, 0.8, n), r.uniform(-1.6, 1.4, n)))
# depth: some of the left-end dots are close to the camera (out of focus)
_r = np.random.default_rng(29)
LEFT['wedge'] = True
_sh = LEFT['shape']
LEFT['frac_u'] = np.where(_r.uniform(0, 1, _sh) < 0.88, _r.uniform(-0.85, 0.8, _sh), _r.uniform(-1.6, 1.4, _sh))
LEFT['depth'] = np.where(_r.uniform(0, 1, _sh) < 0.6 * np.exp(-np.clip(LEFT['x'], 0, None) / 75),   # out-of-focus only at the very edge
 np.where(_r.uniform(0, 1, _sh) < 0.35, 2, 1), 0)
LEFT['amp'] = LEFT['amp'] * 0.6 * (1 + 1.2 * np.exp(-np.clip(LEFT['x'], 0, None) / 170) + 0.6 * np.exp(-((LEFT['x'] - 230) / 90) ** 2))
MIDP['amp'] = MIDP['amp'] * 1.05
RIGHTP['amp'] = RIGHTP['amp'] * 1.05
DUST = make_twinklers(22, 24, lambda r, n: r.uniform(0, W, n), lambda r, n: r.uniform(-4.5, 4.5, n), kmin=6, kmax=16)
DUST['amp'] = DUST['amp'] * 0.45


def splat(buf, px, py, val):
    x0 = np.floor(px).astype(int); y0 = np.floor(py).astype(int)
    fx = px - x0; fy = py - y0
    for dx, dy, wgt in ((0, 0, (1 - fx) * (1 - fy)), (1, 0, fx * (1 - fy)), (0, 1, (1 - fx) * fy), (1, 1, fx * fy)):
        xx = x0 + dx; yy = y0 + dy
        ok = (xx >= 0) & (xx < W) & (yy >= 0) & (yy < H)
        np.add.at(buf, (yy[ok], xx[ok]), (val * wgt)[ok])


def bright_y(xi, u):
    """y where the ribbon's brightness in column xi reaches quantile u (dots favour bright parts)."""
    rib = RIBNOW[0]
    cols = rib[:, xi] ** 1.6 + 1e-4
    cdf = np.cumsum(cols, axis=0)
    cdf /= cdf[-1:, :]
    return (cdf < np.clip(u, 0.005, 0.995)[None, :]).sum(axis=0).astype(np.float32)


RIBNOW = [None]


def twinkle_pos(ps, t, c, lower):
    p = TAU * t / T
    life = T / ps['k']
    u = t / life + ps['ph0']
    cyc = np.floor(u)
    a = u - cyc
    idx = np.mod(cyc, ps['k']).astype(int)
    col = np.arange(ps['n'])
    get = lambda key: ps[key][idx, col]
    px = get('x') + get('vx') * a * life
    xi = np.clip(px, 0, W - 1).astype(int)
    half = np.maximum(lower[xi] - c[xi], 30)
    frac = get('frac')
    if ps.get('wedge'):
        # left end: a wedge on the sheet's centre/upper part at the screen edge; from ~200 px on,
        # spread evenly over the whole sheet like the reference
        spread = 75 * np.clip(1 - px / 420, 0, 1) + 24
        wedge = c[xi] + frac * spread
        fu = get('frac_u')
        ftop, fbot = FILM[0]
        even = np.where(np.abs(fu) <= 0.85, bright_y(xi, 0.5 + 0.5 * fu / 0.85),
                        ftop[xi] + (0.5 + 0.5 * fu) * (fbot[xi] - ftop[xi]))
        wgt = np.clip(1 - px / 220, 0, 1)
        py = wgt * wedge + (1 - wgt) * even
    else:
        ftop, fbot = FILM[0]
        py = np.where(np.abs(frac) <= 0.85, bright_y(xi, 0.5 + 0.5 * frac / 0.85),
                      ftop[xi] + (0.5 + 0.5 * frac) * (fbot[xi] - ftop[xi]))
    py = py + get('vy') * a * life
    # envelope: fade in, steady, fade out
    e = np.clip(np.minimum(a, 1 - a) / FADE, 0, 1)
    env = e * e * (3 - 2 * e)
    shimmer = 1 - ps['depth_s'] * (0.5 + 0.5 * np.sin(ps['ks'] * p + ps['phs']))
    return px, py, get('amp') * env * shimmer


def particles(t, c, lower):
    small = np.zeros((H, W), np.float32)
    med = np.zeros((H, W), np.float32)
    big = np.zeros((H, W), np.float32)
    for ps in (LEFT, MIDP, RIGHTP):
        px, py, val = twinkle_pos(ps, t, c, lower)
        if 'depth' in ps:
            life = T / ps['k']
            idx = np.mod(np.floor(t / life + ps['ph0']), ps['k']).astype(int)
            d = ps['depth'][idx, np.arange(ps['n'])]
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
    RIBNOW[0] = rib
    # soft light pooled in the sheet at its left end
    glow = 0.88 * np.exp(-(xs[None, :] / 260.0) ** 2 - ((np.arange(H)[:, None] - lower[0] + 40) / 150.0) ** 2) * MOTTLE
    val = rib + glow.astype(np.float32)
    img = 255 * (1 - np.exp(-val * GAIN))
    if TONE_LUT is not None:                     # tone curve fitted to the reference's ribbon brightness
        img = np.interp(img, TONE_LUT[0], TONE_LUT[1]).astype(np.float32)
    if RIBBON_ONLY:
        return img
    pts = particles(t, c, lower) * 255 if PARTICLES else 0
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
        step = int(sys.argv[4]) if len(sys.argv) > 4 else 1
        for i in range(a, b, step):
            sys.stdout.buffer.write(frame(i).tobytes())
