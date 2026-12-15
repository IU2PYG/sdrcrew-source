# SSTV self-test (no radio needed)

Measures how well `SstvEngine` decodes weak and mistuned signals, against the image that was encoded.

```
pip install pysstv pillow numpy
python gen.py clean MartinM1 ScottieS1 Robot36 PD120 PD90   # clean 8 kHz WAVs + truth_<mode>.rgb, in this folder
python gen.py variants                                      # <mode>__snr<dB>__off<Hz>.wav: noise in 300-2800 Hz and a tuning error
python gen.py novis                                         # same without the VIS header (the decoder must start from the sync pulses)
python gen.py falsepos                                      # noise / speech-like / FT8-like / a non-SSTV pulse train: no image may start
dotnet run -c Release -- . [name,filter,...]                # decodes every WAV, prints rows decoded and the error
```
`MAEtrue` is the mean absolute pixel error (0-255) against the encoded image; `MAEclean` against the clean decode of the same mode.
`DUMP=1` also writes the decoded pictures as `_img/*.ppm`. The harness sets `SDRCREW_SSTV_DIR` itself (nothing is written
to the user's pictures folder).

## What to expect (2026-10-15, after the sensitivity rework)
| signal | before | after |
|---|---|---|
| 30 dB SNR, tuned 100 Hz off | no picture (VIS never matched) | same quality as perfectly tuned, error ~8 |
| 15 dB SNR | starts, 0-9 lines of 256 | whole picture, error 16-23 (Robot 36: 29) |
| 12 dB / 9 dB SNR | nothing | whole picture, error 20-29 / 25-43 (noisy but recognisable) |
| 3 fades of 0.6-2.5 s at 15 dB | picture lost at the first fade | whole picture |
| VIS header lost (silence in its place), 30..9 dB | nothing ever | mode recognised from the sync-pulse train (5 pulses), whole picture, same error as with VIS |
| 5 min of noise, speech, FT8-like tones, a 1 s pulse train | - | no image started |
`pySSTV` encodes Martin M2 / Scottie S2 at 160 px wide, SstvEngine decodes the real 320 px, so those two read a high MAEtrue by design.
