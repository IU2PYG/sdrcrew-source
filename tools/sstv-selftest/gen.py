"""Generates clean SSTV test audio (8 kHz, 16-bit mono WAV) with pySSTV, then noisy / mistuned variants of it.

usage: python gen.py clean            -> clean_<mode>.wav for the test modes
       python gen.py variants         -> <mode>__snr<dB>__off<Hz>.wav for the sweep
       python gen.py novis            -> <mode>__novis<dB>__off<Hz>.wav: the VIS header replaced by silence (start from the sync pulses)
       python gen.py falsepos         -> FALSEPOS_*.wav: noise, speech-like, FT8-like and a non-SSTV pulse train (must NOT start an image)
SNR is measured in a 2.5 kHz band (300-2800 Hz) like a receiver's SSB passband: signal power / (noise density * 2500).
"""
import os, sys, wave
import numpy as np
from PIL import Image, ImageDraw
from pysstv import color

HERE = os.path.dirname(os.path.abspath(__file__))
MODES = {'MartinM1': color.MartinM1, 'ScottieS1': color.ScottieS1, 'Robot36': color.Robot36, 'PD120': color.PD120, 'PD90': color.PD90,
         'MartinM2': color.MartinM2, 'ScottieS2': color.ScottieS2,
         'ScottieDX': color.ScottieDX, 'PD50': color.PD50 if hasattr(color,'PD50') else color.PD90, 'PD180': color.PD180, 'WraaseSC2180': color.WraaseSC2180, 'PasokonP3': color.PasokonP3}
FS = 8000

def test_image(w, h):
    # smooth photo-like content: gradients + shapes, so pixel errors show up as differences against the clean decode
    im = Image.new('RGB', (w, h))
    px = im.load()
    for y in range(h):
        for x in range(w):
            px[x, y] = (int(255 * x / w), int(255 * y / h), int(127 + 120 * np.sin((x + y) / 35.0)))
    d = ImageDraw.Draw(im)
    d.ellipse((w * 0.15, h * 0.15, w * 0.45, h * 0.6), fill=(240, 200, 40), outline=(0, 0, 0), width=4)
    d.rectangle((w * 0.55, h * 0.3, w * 0.9, h * 0.8), fill=(30, 60, 200), outline=(255, 255, 255), width=4)
    d.text((w * 0.1, h * 0.85), 'SDRCrew SSTV TEST', fill=(255, 255, 255))
    return im

def write_wav(path, x):
    x = np.clip(x, -1, 1)
    with wave.open(path, 'wb') as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(FS)
        w.writeframes((x * 32000).astype('<i2').tobytes())

def read_wav(path):
    with wave.open(path, 'rb') as w:
        assert w.getframerate() == FS
        return np.frombuffer(w.readframes(w.getnframes()), dtype='<i2').astype(np.float64) / 32000

def clean(name):
    cls = MODES[name]
    im = test_image(cls.WIDTH, cls.HEIGHT)
    s = cls(im, FS, 16)
    s.vox_enabled = False
    samples = np.array(list(s.gen_samples()), dtype=np.float64)
    # 1.5 s of silence before and after so the engine sees a cold start and an ending
    pad = np.zeros(int(1.5 * FS))
    samples = samples / np.max(np.abs(samples))
    out = np.concatenate([pad, samples * 0.7, pad])
    write_wav(os.path.join(HERE, f'clean_{name}.wav'), out)
    open(os.path.join(HERE, f'truth_{name}.rgb'), 'wb').write(np.asarray(im.convert('RGB'), dtype=np.uint8).tobytes())
    print(name, len(out) / FS, 's')

def band_noise(n, rng):
    # white noise limited to 300-2800 Hz (what an SSB filter leaves), unit power inside that band after scaling by caller
    spec = np.fft.rfft(rng.standard_normal(n))
    f = np.fft.rfftfreq(n, 1 / FS)
    spec[(f < 300) | (f > 2800)] = 0
    return np.fft.irfft(spec, n)

def shift(x, hz):
    n = len(x)
    spec = np.fft.fft(x)
    h = np.zeros(n); h[0] = 1
    if n % 2 == 0: h[n // 2] = 1; h[1:n // 2] = 2
    else: h[1:(n + 1) // 2] = 2
    a = np.fft.ifft(spec * h)
    t = np.arange(n) / FS
    return np.real(a * np.exp(2j * np.pi * hz * t))

def variants():
    rng = np.random.default_rng(12345)
    for name in MODES:
        p = os.path.join(HERE, f'clean_{name}.wav')
        if not os.path.exists(p):
            continue
        x = read_wav(p)
        active = np.abs(x) > 0.01
        sig_power = np.mean(x[active] ** 2)
        for snr in (30, 20, 15, 12, 9, 6):
            for off in (0, 100, -100, 200):
                if off != 0 and snr not in (30, 15, 9): continue
                y = shift(x, off) if off else x
                noise = band_noise(len(y), rng)
                noise *= np.sqrt(sig_power / (10 ** (snr / 10)) / np.mean(noise ** 2) * (2500 / 2500))
                # noise power is already confined to the 2.5 kHz band, so "signal / noise" there is the SNR
                write_wav(os.path.join(HERE, f'{name}__snr{snr}__off{off}.wav'), y + noise)
        print('variants', name)

def novis():
    rng = np.random.default_rng(99)
    vis0 = int(1.5 * FS); vis1 = vis0 + int(0.91 * FS)
    for name in MODES:
        p = os.path.join(HERE, f'clean_{name}.wav')
        if not os.path.exists(p): continue
        base = read_wav(p); x = base.copy(); x[vis0:vis1] = 0
        sig = np.mean(base[np.abs(base) > 0.01] ** 2)
        for snr, off in ((30, 0), (15, 0), (12, 0), (15, 100), (9, 0)):
            y = shift(x, off) if off else x
            n = band_noise(len(y), rng); n *= np.sqrt(sig / (10 ** (snr / 10)) / np.mean(n ** 2))
            write_wav(os.path.join(HERE, f'{name}__novis{snr}__off{off}.wav'), y + n)

def burst():
    # interference in the middle of the picture: 5 s and 12 s where the signal is buried under loud band noise (like a QRM burst or a deep fade)
    rng = np.random.default_rng(7)
    for name in MODES:
        p = os.path.join(HERE, f'clean_{name}.wav')
        if not os.path.exists(p): continue
        x = read_wav(p).copy()
        sig = np.mean(x[np.abs(x) > 0.01] ** 2)
        for sec in (5, 12):
            y = x.copy()
            a = int(len(y) * 0.45); b = a + int(sec * FS)
            n = band_noise(b - a, rng); n *= np.sqrt(sig * 30 / np.mean(n ** 2))
            y[a:b] = y[a:b] * 0.02 + n
            write_wav(os.path.join(HERE, f'{name}__burst{sec}s.wav'), y)

def falsepos():
    rng = np.random.default_rng(5)
    def band(n, level):
        b = band_noise(n, rng); return b * level / np.std(b)
    write_wav(os.path.join(HERE, 'FALSEPOS_noise__x.wav'), band(FS * 300, 0.2))
    t = np.arange(int(0.16 * FS)) / FS
    syms = np.concatenate([np.sin(2 * np.pi * (1500 + 6.25 * rng.integers(0, 8)) * t) for _ in range(750)])
    write_wav(os.path.join(HERE, 'FALSEPOS_ft8__x.wav'), syms * 0.5 + band(len(syms), 0.05))
    z = np.zeros(FS * 120)
    for k in range(100):
        a = int((2 + k) * FS); b = a + int(0.009 * FS); z[a:b] = np.sin(2 * np.pi * 1200 * np.arange(b - a) / FS) * 0.6
    write_wav(os.path.join(HERE, 'FALSEPOS_pulses1s__x.wav'), z + band(len(z), 0.05))

if __name__ == '__main__':
    if sys.argv[1] == 'clean':
        for m in (sys.argv[2:] or MODES): clean(m)
    elif sys.argv[1] == 'novis': novis()
    elif sys.argv[1] == 'falsepos': falsepos()
    elif sys.argv[1] == 'burst': burst()
    else:
        variants()
