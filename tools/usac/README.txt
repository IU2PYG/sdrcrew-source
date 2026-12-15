USAC test-vector tooling (paths are those of the development PC):
- gen_usac_tables.py <out.cs>   : extracts the ROM tables of libxaac (C:\fl\libxaac) into UsacTables.cs
- gen_lpd_tables.py <out.cs>    : the same for the LPD tables (AVQ, LSF codebook, ACELP gains, filters) into UsacLpdTables.cs
- mkwav.py / mkwav2.py / mkwav3.py / mkwav4.py : test audio (crn1 decoded audio resampled, with added transients; speech and music alternating, with clicks)
- mkstream.sh <name> <wav> ...  : libxaac encoder (usac_fd / usac_switched) -> cutpreroll.py (drops the pre-roll access unit) -> instrumented libxaac decoder dumps core PCM and bit positions
- modseq.py                     : rewrites window_sequence fields so that STOP_START windows occur (fdM)
- parse_asc.py                  : prints the UsacConfig structure of a stream
- trans.py / modes2.py          : list core mode (FD/LPD) and window sequence per access unit, and the transitions found in a stream
- mdct_probe.c                  : linked against libxaacdec.a it showed that acelp_mdct is a DCT-IV of the half-split ordered input (z0 z2 z4 ... | z(N-1) z(N-3) ...)
The libxaac decoder must be built with dumps in ixheaacd_process.c (core_pcm.f32 = time_sample_vector, au_bits.txt = bits left after the core data).
Streams: usac_fd -> fdA..fdM (FD only), usac_switched -> sw7..sw12 (FD <-> LPD transitions, 1024 and 768 lines); the real recordings crn1, crn1_full, bbc, drm6030 are
in research_notes/xheaac with their references (*.core_pcm.f32, *.au_bits.txt). The numbering of a dump shifts after an access unit that libxaac drops (damaged data).
Build note: link with TMP=/c/fl/tmp TEMP=/c/fl/tmp exported in the same shell (and -pipe in the C flags), else gcc/ld cannot create temp files.
