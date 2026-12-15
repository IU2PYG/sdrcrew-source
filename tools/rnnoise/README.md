# RNNoise (riduzione del rumore con rete neurale)

`rnnoise.dll` è RNNoise di Xiph.Org (Jean-Marc Valin et al., licenza BSD, vedi COPYING.txt), compilata senza modifiche
dal sorgente https://github.com/xiph/rnnoise insieme ai pesi del modello pubblicati dal progetto
(https://media.xiph.org/rnnoise/models/rnnoise_data-0a8755f8e2d834eff6a54714ecc7d75f9932e845df35f8b59bc52a7cfe6e8b37.tar.gz,
SHA-256 = nome del file, controllato).

Come rifarla (MinGW-w64 a 64 bit):

```
git clone https://github.com/xiph/rnnoise ; cd rnnoise
# scaricare il tar.gz dei pesi indicato in model_version, estrarre src/rnnoise_data.c e .h dentro src/
gcc -shared -O2 -static-libgcc -DCOMPILE_DLL -DRNNOISE_BUILD -Iinclude -Isrc -o rnnoise.dll \
  src/denoise.c src/rnn.c src/pitch.c src/kiss_fft.c src/celt_lpc.c src/nnet.c src/nnet_default.c \
  src/parse_lpcnet_weights.c src/rnnoise_data.c src/rnnoise_tables.c -lm
```

Compilata solo con SSE2 (nessun AVX) per girare su qualsiasi PC. Usata da `Services/NeuralDenoiser.cs`.
