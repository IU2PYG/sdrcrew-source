import wave, numpy as np
from scipy.signal import resample_poly
out = r"C:\fl\usaccore_work\enc"
w = wave.open(r"F:\Source\SdrHub\research_notes\xheaac\crn1_ref.wav")
x = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(np.float64); fs = w.getframerate()
rng = np.random.default_rng(3)
def save(name, y, rate):
    y = np.clip(np.round(y), -32768, 32767).astype("<i2")
    f = wave.open(out + "\\" + name, "wb"); f.setnchannels(1); f.setsampwidth(2); f.setframerate(rate); f.writeframes(y.tobytes()); f.close()
for rate, tag in [(24000, "24k"), (32000, "32k")]:
    sp = resample_poly(x, rate // 800, fs // 800)
    n = len(sp)
    t = np.arange(n) / rate
    # music like: several harmonic notes changing every 0.5 s, plus noise
    mus = np.zeros(n)
    notes = [220, 277, 330, 392, 440, 523]
    for k in range(int(n / rate / 0.5) + 1):
        a = int(k * 0.5 * rate); b = min(n, int((k + 1) * 0.5 * rate))
        f0 = notes[rng.integers(0, len(notes))] * (1 + 0.003 * np.sin(2 * np.pi * 5 * t[a:b]))
        ph = 2 * np.pi * np.cumsum(f0) / rate
        seg = sum(np.sin(h * ph) / h for h in range(1, 12))
        mus[a:b] = 4000 * seg * np.hanning(b - a) ** 0.3
    mus += rng.standard_normal(n) * 150
    y = np.where(((t // 3) % 2) == 0, sp * 0.8, mus)       # 3 s speech, 3 s music
    save("m_%s.wav" % tag, y, rate)
