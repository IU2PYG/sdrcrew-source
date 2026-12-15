"""Segnale IQ SINTETICO di una banda FM (per le schermate dimostrative del sito): 7 stazioni FM con audio finto, pilota stereo,
rumore di fondo. Non e' una registrazione: e' generato qui. Uscita: cu8 a 2,048 MS/s centrato su 98,0 MHz."""
import numpy as np, sys
out = sys.argv[1]
fs = 2_048_000; secs = 6; n = fs * secs
rng = np.random.default_rng(11)
t = np.arange(n) / fs
sig = np.zeros(n, dtype=np.complex128)
# (scostamento Hz, ampiezza, tono base, stereo)
stations = [(-850e3, 0.30, 330, True), (-500e3, 0.55, 440, True), (-250e3, 0.95, 520, True), (100e3, 0.40, 380, True),
            (420e3, 0.70, 610, True), (700e3, 0.25, 290, False), (950e3, 0.45, 480, True)]
def audio(base, seed):
    r = np.random.default_rng(seed)
    a = np.zeros(n)
    for k in range(1, 7):                                   # "musica": toni che cambiano nota ogni tanto
        f = base * k * (1 + 0.04 * np.sin(2 * np.pi * (0.3 + 0.1 * k) * t))
        a += np.sin(2 * np.pi * np.cumsum(f) / fs) * (0.5 / k) * (0.6 + 0.4 * np.sin(2 * np.pi * (0.7 + 0.2 * k) * t + r.random() * 6))
    a += 0.15 * np.convolve(r.standard_normal(n), np.ones(8) / 8, 'same')
    return a / np.max(np.abs(a))
for i, (off, amp, base, stereo) in enumerate(stations):
    l = audio(base, 100 + i); r_ = audio(base * 1.25, 200 + i)
    m = (l + r_) / 2
    mpx = 0.85 * m
    if stereo:
        mpx += 0.09 * np.sin(2 * np.pi * 19000 * t) + 0.35 * ((l - r_) / 2) * np.sin(2 * np.pi * 38000 * t)
    dev = 60e3
    ph = 2 * np.pi * np.cumsum(mpx) * dev / fs + 2 * np.pi * off * t
    sig += amp * np.exp(1j * ph)
sig += 0.012 * (rng.standard_normal(n) + 1j * rng.standard_normal(n))      # rumore di fondo
sig = sig / (np.max(np.abs(sig)) * 1.1)
iq = np.empty(2 * n, dtype=np.uint8)
iq[0::2] = np.clip(sig.real * 127 + 127.5, 0, 255).astype(np.uint8)
iq[1::2] = np.clip(sig.imag * 127 + 127.5, 0, 255).astype(np.uint8)
iq.tofile(out)
print('ok', out, iq.nbytes / 1e6, 'MB')
