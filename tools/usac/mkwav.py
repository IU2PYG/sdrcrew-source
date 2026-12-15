import wave, numpy as np
from scipy.signal import resample_poly

src = r"F:\Source\SdrHub\research_notes\xheaac\crn1_ref.wav"
out = r"C:\fl\usaccore_work\enc"
w = wave.open(src)
x = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(np.float64)
fs = w.getframerate()
print("src", fs, len(x))


def save(name, y, rate):
    y = np.clip(np.round(y), -32768, 32767).astype("<i2")
    f = wave.open(out + "\\" + name, "wb")
    f.setnchannels(1); f.setsampwidth(2); f.setframerate(rate)
    f.writeframes(y.tobytes()); f.close()
    print(name, rate, len(y))


# transient track: noise bursts / clicks added to the audio
rng = np.random.default_rng(1)


def with_transients(y, rate):
    y = y.copy()
    for t in np.arange(0.4, len(y) / rate - 0.1, 0.37):
        i = int(t * rate)
        n = int(0.004 * rate)
        y[i:i + n] += rng.standard_normal(n) * 9000 * np.exp(-np.arange(n) / (0.001 * rate))
    return y


for rate, tag in [(48000, "48k"), (32000, "32k"), (38400, "38k4"), (24000, "24k"), (16000, "16k"), (12000, "12k"), (8000, "8k")]:
    y = x if rate == fs else resample_poly(x, rate // 800, fs // 800)
    save(f"a_{tag}.wav", y, rate)
    save(f"t_{tag}.wav", with_transients(y, rate), rate)
