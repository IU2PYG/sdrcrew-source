# Makes test vectors for RiceBench with libaec (pip install imagecodecs numpy, in a throw-away venv):
#   python make_vectors_with_libaec.py out_folder
# Each vector: vN.enc (libaec output), vN.raw (the samples, 16-bit little endian), vN.txt ("bits rsi preprocess width").
import sys, os, numpy as np, imagecodecs
out = sys.argv[1]; os.makedirs(out, exist_ok=True); rng = np.random.default_rng(11)
def make(n, w):
    parts = []; pos = 0
    while pos < w:
        L = int(rng.integers(8, 400)); kind = rng.integers(0, 5); xs = np.arange(L); base = int(rng.integers(0, 2 ** n))
        if kind == 0: seg = np.full(L, base)
        elif kind == 1: seg = base + rng.normal(0, 2, L)
        elif kind == 2: seg = base + (2 ** (n - 3)) * np.sin(xs / float(rng.integers(3, 40)))
        elif kind == 3: seg = rng.integers(0, 2 ** n, L)
        else: seg = base + np.cumsum(rng.integers(-3, 4, L))
        parts.append(seg); pos += L
    return np.clip(np.concatenate(parts)[:w], 0, 2 ** n - 1).astype(np.uint8 if n <= 8 else np.uint16)
i = 0
for n in (3, 4, 8, 10, 12, 16):
    for w in (96, 512, 2000, 5424):
        for seed in range(5):
            a = make(n, w)
            for rsi in (max(1, w // 16), 64, 16, 128):
                flags = 8 | (4 if n <= 8 else 0)
                try: enc = imagecodecs.aec_encode(a, bitspersample=n, flags=flags, blocksize=16, rsi=rsi)
                except Exception: continue
                open(f'{out}/v{i}.enc', 'wb').write(enc); open(f'{out}/v{i}.raw', 'wb').write(a.astype('<u2').tobytes()); open(f'{out}/v{i}.txt', 'w').write(f'{n} {rsi} 1 {w}\n'); i += 1
print(i, 'vectors')
