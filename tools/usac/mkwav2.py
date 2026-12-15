import wave, numpy as np
from scipy.signal import resample_poly
out = r"C:\fl\usaccore_work\enc"
w = wave.open(r"F:\Source\SdrHub\research_notes\xheaac\crn1_ref.wav")
x = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(np.float64); fs = w.getframerate()
rng = np.random.default_rng(7)
def save(name, y, rate):
    y = np.clip(np.round(y), -32768, 32767).astype("<i2")
    f = wave.open(out + "\\" + name, "wb"); f.setnchannels(1); f.setsampwidth(2); f.setframerate(rate); f.writeframes(y.tobytes()); f.close()
for rate, tag in [(24000, "24k"), (32000, "32k")]:
    y = resample_poly(x, rate // 800, fs // 800).copy()
    # trains of closely spaced transients so that consecutive frames each hold one
    for t0 in np.arange(0.3, len(y) / rate - 0.3, 0.9):
        for j in range(6):
            i = int((t0 + j * 0.043) * rate)
            n = int(0.003 * rate)
            y[i:i + n] += rng.standard_normal(n) * 12000 * np.exp(-np.arange(n) / (0.0008 * rate))
    save("b_%s.wav" % tag, y, rate)
