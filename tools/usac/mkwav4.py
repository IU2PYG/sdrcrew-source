import wave, numpy as np
out = r"C:\fl\usaccore_work\enc"
rng = np.random.default_rng(11)
def load(n):
    w = wave.open(out + "\\" + n); x = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(np.float64); return x, w.getframerate()
def save(name, y, rate):
    y = np.clip(np.round(y), -32768, 32767).astype("<i2")
    f = wave.open(out + "\\" + name, "wb"); f.setnchannels(1); f.setsampwidth(2); f.setframerate(rate); f.writeframes(y.tobytes()); f.close()
for src, dst in [("m_24k.wav", "mt_24k.wav"), ("m_32k.wav", "mt_32k.wav")]:
    y, r = load(src); y = y.copy()
    # clicks over the whole signal, denser in the music parts
    for t in np.arange(0.2, len(y) / r - 0.2, 0.23):
        i = int(t * r); n = int(0.003 * r)
        y[i:i + n] += rng.standard_normal(n) * 10000 * np.exp(-np.arange(n) / (0.0008 * r))
    save(dst, y, r)
