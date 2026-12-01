#!/usr/bin/env python3
"""Synthesizes an original ambient score for the reel, timed to the scene cuts. usage: music.py OUT.wav"""
import sys
import numpy as np
from scipy.signal import butter, sosfilt, fftconvolve
from scipy.io import wavfile

SR = 48000
import os
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from gen import SCENES  # the cuts follow the scene list, so the score stays in sync with the picture
_ends = np.cumsum([s[1] for s in SCENES])
CUTS = [round(float(e), 3) for e in _ends[:-1]]
TOTAL = round(float(_ends[-1]), 3)
N = int(SR * (TOTAL + 0.5))
rng = np.random.default_rng(7)

L = np.zeros(N); R = np.zeros(N)
STEMS = {}
def stem(name):
    if name not in STEMS: STEMS[name] = (np.zeros(N), np.zeros(N))
    return STEMS[name]

def midi(m):
    return 440.0 * 2 ** ((m - 69) / 12)

def add(sig, start, gain=1.0, pan=0.0, buf=None):
    i = int(start * SR)
    if i >= N: return
    sig = sig[: N - i]
    l = np.cos((pan + 1) * np.pi / 4); r = np.sin((pan + 1) * np.pi / 4)
    (L if buf is None else buf[0])[i:i + len(sig)] += sig * gain * l
    (R if buf is None else buf[1])[i:i + len(sig)] += sig * gain * r

def env(n, a, r, sustain_len=None):
    t = np.arange(n) / SR
    e = np.minimum(1, t / max(a, 1e-4))
    rel_start = n / SR - r
    e *= np.clip((n / SR - t) / max(r, 1e-4), 0, 1)
    return e

def lp(x, fc, order=2):
    return sosfilt(butter(order, fc, "low", fs=SR, output="sos"), x)

def bp(x, lo, hi):
    return sosfilt(butter(2, [lo, hi], "band", fs=SR, output="sos"), x)

# ---- chord plan (D major, 115.2 bpm: one chord every two bars = 4.1625 s)
BEAT = 60 / 115.2
CH = 8 * BEAT
D, B, G, A = 50, 47, 43, 45
CHORDS = [  # (root, voicing as midi notes)
    (D, [62, 66, 69, 73, 76]),  # Dmaj9
    (B, [59, 62, 66, 69, 73]),  # Bm9
    (G, [59, 62, 66, 67, 69]),  # Gmaj9
    (A, [61, 64, 66, 69, 74]),  # A6sus-ish
]

# ---- pad: detuned additive saws, slow swells, darker at the start
pad_buf = (np.zeros(N), np.zeros(N))
k = 0
t0 = 0.0
while t0 < TOTAL:
    root, notes = CHORDS[k % 4]
    dur = CH + 1.6
    n = int(dur * SR)
    t = np.arange(n) / SR
    chord = np.zeros(n)
    for m in notes:
        for det in (-0.07, 0.0, 0.07):
            f0 = midi(m) * 2 ** (det / 12)
            ph = rng.uniform(0, 2 * np.pi)
            for h in range(1, 7):
                chord += np.sin(2 * np.pi * f0 * h * t + ph * h) / h ** 1.3
    brightness = 700 + 1500 * min(1, t0 / 14) * (0.6 if t0 > 61 else 1)
    chord = lp(chord, brightness, 2)
    chord *= env(n, 1.4, 1.8)
    pan = 0.25 * np.sin(k)
    add(chord, t0, 1.0, pan, stem('pad'))
    t0 += CH; k += 1

# ---- sub bass on chord roots from the first cut
k = 0; t0 = 0.0
while t0 < TOTAL:
    root = CHORDS[k % 4][0]
    if 5.0 <= t0 < 61.2:
        n = int(CH * SR); t = np.arange(n) / SR
        f0 = midi(root - 12)
        s = np.sin(2 * np.pi * f0 * t) + 0.25 * np.sin(4 * np.pi * f0 * t)
        add(s * env(n, 0.08, 0.6), t0, 1.0, 0, stem('bass'))
    t0 += CH; k += 1

# ---- pluck arpeggio (Karplus-Strong), eighth notes, enters at the second cut
def pluck(f0, dur=0.9, bright=0.5):
    n = int(dur * SR)
    p = max(2, int(SR / f0))
    buf = rng.uniform(-1, 1, p)
    buf = lp(buf, 2000 + 6000 * bright, 1)
    out = np.zeros(n)
    for i in range(n):
        out[i] = buf[i % p]
        buf[i % p] = 0.5 * (buf[i % p] + buf[(i + 1) % p]) * 0.996
    return out * env(n, 0.002, 0.25)

pluck_cache = {}
PATTERN = [0, 2, 4, 1, 3, 4, 2, 1]
step = BEAT / 2
t0 = 9.2 - (9.2 % step)
i = 0
while t0 < 61.2:
    k = int(t0 // CH)
    notes = CHORDS[k % 4][1]
    m = notes[PATTERN[i % 8]] + 12
    if m not in pluck_cache:
        pluck_cache[m] = pluck(midi(m))
    vel = 0.55 + 0.45 * (1 if i % 4 == 0 else 0.6) * (0.9 + 0.1 * rng.random())
    add(pluck_cache[m], t0, vel, 0.35 * np.sin(i * 0.9), stem('arp'))
    t0 += step; i += 1

# ---- soft kick and shaker, the middle section only
def kick():
    n = int(0.45 * SR); t = np.arange(n) / SR
    f = 42 + 80 * np.exp(-t * 28)
    return np.sin(2 * np.pi * np.cumsum(f) / SR) * np.exp(-t * 7)
KICK = kick()
def shaker():
    n = int(0.09 * SR)
    return bp(rng.uniform(-1, 1, n), 6000, 12000) * env(n, 0.004, 0.08)
t0 = 14.6 - (14.6 % BEAT) + BEAT
b = 0
while t0 < 55.6:
    if b % 2 == 0:
        add(KICK, t0, 1.0, 0, stem('kick'))
    add(shaker(), t0 + BEAT / 2, 1.0, 0.3, stem('shaker'))
    t0 += BEAT; b += 1

# ---- transitions: rising filtered-noise whoosh into each cut, a soft low thump on it
def whoosh(dur=0.9):
    n = int(dur * SR); t = np.arange(n) / SR
    noise = rng.uniform(-1, 1, n)
    out = np.zeros(n)
    chunks = 24
    for c in range(chunks):
        a, z = c * n // chunks, (c + 1) * n // chunks
        fc = 300 * (16 ** (c / chunks))
        out[a:z] = bp(noise, fc, fc * 2.2)[a:z]
    return out * (t / dur) ** 2.2 * env(n, 0.01, 0.05)
def thump():
    n = int(1.2 * SR); t = np.arange(n) / SR
    f = 36 + 40 * np.exp(-t * 10)
    return np.sin(2 * np.pi * np.cumsum(f) / SR) * np.exp(-t * 3.5)
for c in CUTS:
    add(whoosh(), c - 0.9, 1.0, 0, stem('whoosh'))
    add(thump(), c, 1.0, 0, stem('thump'))

# ---- bells: logo reveal, title word, outro logo
def bell(f0, dur=4.0):
    n = int(dur * SR); t = np.arange(n) / SR
    s = np.zeros(n)
    for ratio, amp, dec in ((1, 1, 1.4), (2.0, .5, 2.2), (2.76, .35, 3.0), (5.4, .18, 5.0), (8.93, .08, 7.0)):
        s += amp * np.sin(2 * np.pi * f0 * ratio * t) * np.exp(-t * dec)
    return s * env(n, 0.003, 0.4)
add(thump() * 1.6, 0.30, 1.0, 0, stem('thump'))
add(bell(midi(74)), 0.95, 1.0, -0.2, stem('bell'))
add(bell(midi(81)), 1.25, 0.6, 0.25, stem('bell'))
add(bell(midi(78)), 61.35, 0.9, 0.1, stem('bell'))
add(bell(midi(86)), 61.75, 0.5, -0.25, stem('bell'))

# ---- reverb: synthetic stereo impulse responses
def ir(seed, sec=3.2):
    r = np.random.default_rng(seed)
    n = int(sec * SR); t = np.arange(n) / SR
    x = r.uniform(-1, 1, n) * np.exp(-t * 2.3)
    return lp(x, 6000, 1)
irl, irr = ir(1), ir(2)
# target loudness of each stem's loud passages, in dB relative to the pad
LEVEL = {'pad': 0, 'arp': -3, 'bass': -6, 'kick': -8, 'shaker': -20, 'whoosh': -8, 'thump': -9, 'bell': -4}
SEND = {'pad': .9, 'arp': .7, 'bass': 0, 'kick': .05, 'shaker': .3, 'whoosh': .5, 'thump': .2, 'bell': 1.0}
def loud(x):
    w = int(SR * .4); c = np.concatenate([[0], np.cumsum(x * x)]); r = np.sqrt(np.maximum(c[w:] - c[:-w], 0) / w)
    return np.percentile(r[r > 1e-6], 95) if np.any(r > 1e-6) else 1
dryL = np.zeros(N); dryR = np.zeros(N); sendL = np.zeros(N); sendR = np.zeros(N)
for name, (a, b) in STEMS.items():
    g = 10 ** (LEVEL[name] / 20) / loud(a + b)
    print(f"{name:7s} gain {g:9.4f}")
    dryL += a * g; dryR += b * g; sendL += a * g * SEND[name]; sendR += b * g * SEND[name]
wetL = fftconvolve(sendL, irl)[:N] * 0.05
wetR = fftconvolve(sendR, irr)[:N] * 0.05
outL = dryL + wetL; outR = dryR + wetR

# master: gentle high-pass, fade in/out, soft clip, normalize
hp = butter(2, 30, "high", fs=SR, output="sos")
outL = sosfilt(hp, outL); outR = sosfilt(hp, outR)
t = np.arange(N) / SR
fade = np.clip(t / 0.4, 0, 1) * np.clip((TOTAL + 0.3 - t) / 3.2, 0, 1)
outL *= fade; outR *= fade
peak = max(np.abs(outL).max(), np.abs(outR).max())
outL /= peak; outR /= peak
outL = np.tanh(outL * 1.4) / np.tanh(1.4) * 0.89
outR = np.tanh(outR * 1.4) / np.tanh(1.4) * 0.89
st = np.stack([outL, outR], axis=1)[: int(TOTAL * SR)]
wavfile.write(sys.argv[1], SR, (st * 32767).astype(np.int16))
print("wrote", sys.argv[1], f"{len(st) / SR:.1f}s")
