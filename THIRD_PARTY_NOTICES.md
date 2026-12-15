# Third-party notices

SDRCrew is GPLv3. Protocol constants and test material from the following permissively licensed projects were used; their notices are reproduced here.

## JAERO (Inmarsat Aero decoder) - https://github.com/jontio/JAERO

Used for: the frame, interleaver, scrambler, FEC and signal-unit constants of the Inmarsat Aero 600/1200/10500 bit/s P channel (receiver code in `AeroP.cs` and `AeroPMsk.cs` is written independently), and its public 600 bit/s audio sample for verification. The 8400 bit/s C channel (`AeroC.cs`, also written independently) uses its framing constants and was checked on its public 8400 bit/s sample.

```
The MIT License (MIT)

Copyright (c) 2015-2019 Jonathan Olds

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.


```


## ORBCOMM-receiver (packet table, Fletcher check, ephemeris scaling)
https://github.com/fbieberly/ORBCOMM-receiver

MIT License

Copyright (c) 2021 Frank Bieberly

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.


## xng (crate xng-mode-iridium: Iridium frame layer, ported from iridium-toolkit BSD-2) 
https://github.com/airframesio/xng - dual licence MIT OR Apache-2.0; iridium-toolkit https://github.com/muccc/iridium-toolkit (BSD-2-Clause per its README: "(c) Sec & schneider ... licensed under the 2-Clause BSD License")

MIT License

Copyright (c) 2023-2026 Kevin Elliott and the xng contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.


## xdsopl/LDPC (DVB-S2 short-frame LDPC address tables, laid out into DvbS2LdpcShortTables.cs)
https://github.com/xdsopl/LDPC - 0BSD

Copyright (C) 2018 by Ahmet Inan <xdsopl@gmail.com>

Permission to use, copy, modify, and/or distribute this software for any purpose with or without fee is hereby granted.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.


## pygac (coefficienti di calibrazione AVHRR MetOp-A/B/C)
https://github.com/pytroll/pygac - Apache-2.0. Nel codice sono usati solo i valori numerici pubblicati (A, B, numero d onda centrale, radianza dello spazio, termini di non linearita, polinomi dei termometri); la catena di calcolo e quella del NOAA KLM User Guide 7.1.2.4 / EUMETSAT.


## Natural Earth (coste, ne_50m_coastline)
https://www.naturalearthdata.com - dominio pubblico. One_Sgp4 (https://github.com/1manprojects/one_Sgp4, MIT, Copyright 2017 Nikolai Reed) e gia una dipendenza NuGet del progetto.

## mbelib (vocoder AMBE+2: algoritmi e tabelle portati in C#: AmbePlus2Decoder.cs, MbeTables.cs)
https://github.com/szechyjs/mbelib - ISC

Copyright (C) 2010 mbelib Author
GPG Key ID: 0xEA5EFE2C (9E7A 5527 9CDC EBF7 BF1B  D772 4F98 E863 EA5E FE2C)

Permission to use, copy, modify, and/or distribute this software for any purpose with or without fee is hereby granted, provided that the above copyright notice and this permission notice appear in all copies.

THE SOFTWARE IS PROVIDED "AS IS" AND ISC DISCLAIMS ALL WARRANTIES WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS.  IN NO EVENT SHALL ISC BE LIABLE FOR ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.

Avviso sui brevetti dell'originale: "This source code is provided for educational purposes only. It is a written description of how certain voice encoding/decoding algorithms could be implemented. Executable objects compiled or derived from this package may be covered by one or more patents. Readers are strongly advised to check for any patent restrictions or licencing requirements before compiling or using this source code." Vedi research_notes/MP_1_brevetti_e_licenze_vocoder.md.

## Codec 2 (vocoder di M17: decodificatore a 3200 bit/s portato in C#: Codec2Decoder.cs, Codec2Tables.cs)
https://github.com/drowe67/codec2 - GNU Lesser General Public License 2.1

Copyright (C) 2010 David Rowe

Il codice C# e una traduzione degli algoritmi del riferimento, solo decodifica; i codebook LSP sono quelli del riferimento. Il protocollo M17 e scritto dalla specifica pubblica (https://spec.m17project.org, GNU Free Documentation License).

## MT63 (Pawel Jalocha, SP9VRC) - as carried in fldigi, https://www.w1hkj.com

Used for: the MT63 modem (`Mt63Modem.cs`, `Mt63Stream.cs`, `Mt63Tables.cs`): the symbol shape and interleave tables, the Walsh encoder/decoder, the time/frequency synchroniser and the data demodulator, ported to C# from `mt63base.cxx` and `dsp.cxx` of fldigi 4.2.x with W1HKJ's variable centre frequency. GPL-3 (same licence as SDRCrew).

```
Copyright (C) 1999-2004 Pawel Jalocha, SP9VRC
Copyright (c) 2007-2011 Dave Freese, W1HKJ
```

## SCAMP (Daniel Marks, KW4TI) - https://github.com/profdc9/fldigi, https://github.com/profdc9/RFBitBanger

Used for: the Golay code, frame layout, bit-edge receive state machine and transmit rules of the SCAMP modes (`ScampProtocol.cs`, `ScampModem.cs`), ported to C# from `scamp_protocol.cxx` and `scamp.cxx` as shipped in fldigi 4.2.x (the modem itself is GPL-3 with fldigi; the protocol file carries this notice).

```
Copyright (c) 2024 Daniel Marks

This software is provided 'as-is', without any express or implied
warranty. In no event will the authors be held liable for any damages
arising from the use of this software.

Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:

1. The origin of this software must not be misrepresented; you must not
   claim that you wrote the original software. If you use this software
   in a product, an acknowledgment in the product documentation would be
   appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
   misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
```

## Ittiam libxaac (xHE-AAC / USAC decoder) - https://github.com/ittiam-systems/libxaac

Apache-2.0, "Copyright (C) 2018 The Android Open Source Project, originally developed and contributed by Ittiam Systems Pvt. Ltd, Bangalore".

Used for: the algorithms, structure, constants and the random-phase table of the enhanced SBR (eSBR) decoder of USAC / xHE-AAC (`Services/Aac/Usac/UsacSbr*.cs`, written in C# following `ixheaacd_sbr_dec.c`, `ixheaacd_env_extr.c`, `ixheaacd_env_dec.c`, `ixheaacd_freq_sca.c`, `ixheaacd_sbrdec_lpfuncs.c`, `ixheaacd_esbr_envcal.c` and `ixheaac_esbr_rom.c`), and its output as the numeric reference of the tests.

Used for: `src/SDRCrew.Web/Services/Aac/Usac/` (UsacCoreDecoder, UsacArithmeticDecoder, UsacFilterbank, UsacTables, and the LPD part UsacLpdFrame, UsacLpdDecoder, UsacLpdTools, UsacLpdTables). The context based arithmetic decoder (algorithm, context handling, escape/LSB coding), its ROM tables (cumulative frequency, hash and lookup tables, extracted by `tools/usac/gen_usac_tables.py`), the USAC scale factor band tables and TNS band limits, the noise filling rule and the window sequence selection follow ixheaacd_arith_dec.c, ixheaacd_rom.c, ixheaacd_aac_rom.c, ixheaacd_spectrum_dec.c, ixheaacd_ext_ch_ele.c, ixheaacd_tns.c and ixheaacd_imdct.c; the LPD (ACELP/TCX) decoder, the algebraic vector quantiser, the FAC and the bass post filter follow ixheaacd_lpc.c, ixheaacd_lpc_dec.c, ixheaacd_acelp_bitparse.c, ixheaacd_acelp_decode.c, ixheaacd_tcx_fwd_alcnx.c, ixheaacd_tcx_fwd_mdct.c, ixheaacd_fwd_alias_cnx.c, ixheaacd_avq_dec.c, ixheaacd_acelp_tools.c, ixheaacd_basic_ops.c and the ROM tables of ixheaacd_avq_rom.c and ixheaacd_rom.c (`UsacLpdTables.cs`, extracted by `tools/usac/gen_lpd_tables.py`). The C# code is floating point and written for this project; the libxaac encoder and decoder were also used offline to produce the test vectors checked by `UsacCoreTests`.

```
Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

     http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
```

## FAAD2 (Freeware Advanced Audio Decoder 2) - https://github.com/knik0/faad2 (libfaad, DRM / error resilience code paths)

Used for: the DRM AAC decoder (`src/SDRCrew.Web/Services/Aac/DrmAacDecoder.cs`, `DrmAacHcr.cs`, `DrmAacSbr.cs`, `Sbr/DrmPs.cs`, `Tables/DrmPsTables.cs`, the DRM switches in `Sbr/SBR.cs`), written in C# following libfaad's `DRM_aac_scalable_main_element()` and `DRM_aac_scalable_main_header()` (syntax.c), `reordered_spectral_data()` (hcr.c: Huffman codeword reordering with the virtual codebooks of VCB11), `huffman_spectral_data_2()` and the LAV check of the virtual codebooks (huffman.c), `faad_check_CRC()` (bits.h: G8 CRC), the reversed SBR data and its CRC in the DRM frame (syntax.c), the DRM switches of `sbr_extension_data()` / `sbr_single_channel_element()` (sbr_syntax.c), `sbrReset()` and the error handling of `NeAACDecDecode()` (sbr_dec.c, decoder.c) and the whole DRM parametric stereo decoder `drm_dec.c` (the tables are extracted by `tools/aac-port/gen_drm_ps_tables.py`). FAAD2 is GPL-2.0-or-later and compatible with this project's GPL-3; faad2 built with its DRM support also produced the reference output of the tests (`DrmAacDecoderTests`).

```
Code from FAAD2 is copyright (c) Nero AG, www.nero.com
FAAD2 - Freeware Advanced Audio (AAC) Decoder including SBR decoding
Copyright (C) 2003-2005 M. Bakker, Nero AG, http://www.nero.com
This program is free software; you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation;
either version 2 of the License, or (at your option) any later version.
```

## Dream (DRM software radio, Volker Fischer, Alexander Kurpiers et al.) - https://sourceforge.net/projects/drm/

Used for: the layout of an AAC audio super frame with unequal error protection (the first bytes of every frame, each followed by its CRC byte, in part A; the rest of the frames in part B) in `DrmAacSuperframe.Split(..., lengthPartA)`, taken from `AACSuperFrame::parse()` of Dream 2.2 (GPL-2.0-or-later); and its decoder, run with a logging faad2 library, produced real DRM AAC frames for the tests (`TestData/drm_aac_golden.bin`).

```
Copyright (C) 2001-2014 Volker Fischer, Alexander Kurpiers and others
```

## rtl_433 - https://github.com/merbanan/rtl_433

Used for: the 433/868 MHz decoder (`src/SDRCrew.Web/Services/Rtl433Native/`), a C# port of rtl_433: pulse detector and analyzer, slicers, bit buffer, checksum helpers, the device decoders (some translated by `tools/rtl433-convert`) and the flex specifications of `conf/`. rtl_433 is GPL-2.0-or-later, used here under GPL-3.

```
Copyright (C) Benjamin Larsson, Christian W. Zuckschwerdt, Tommy Vestermark and the rtl_433 contributors
(each decoder's author is named in the original source file)
This program is free software; you can redistribute it and/or modify it under the terms of the GNU General Public License
as published by the Free Software Foundation; either version 2 of the License, or (at your option) any later version.
```

## DSD-neo - https://github.com/arancormonk/dsd-neo

Used for: C# ports of digital voice decoders in `src/SDRCrew.Web/Services/DigitalVoice/Native/`: the radio path (channel filter and FSK discriminator in `DsdNeoRadio.cs`), the reception of P25 phase 1, NXDN, YSF, M17, dPMR and X2-TDMA (`DsdNeoChannel.cs`, matched filter taps in `DsdNeoTaps.cs`), the DMR receiver (symbol sampler, levels, grid anchor and matched filter in `DsdNeoSymbols.cs`; synchronisation hunt, base and mobile station burst loops and colour-code gate in `DmrReceiver.cs`), D-STAR (`DStarReceiver.cs`, header soft decoder in `DStarFec.cs`), dPMR (`DpmrReceiver.cs`), P25 phase 2 (`P25Phase2Receiver.cs`, `P25Phase2Tables.cs`, `HdqpskDemodulator.cs`), EDACS and ProVoice (`EdacsReceiver.cs`; EDACS message layouts from EDACS-FM by lwvmobile and ledacs by SP5WWP) X2-TDMA (`X2TdmaReceiver.cs`) and DMR data calls, talker alias and position (`DmrData.cs`). The ProVoice vocoder frame (`ImbeDecoder.Decode7100`) is ported from mbelib (ISC). DSD-neo is GPL-3.0-or-later, with parts under the ISC licence of the original DSD.

```
Copyright (C) 2026 by arancormonk <180709949+arancormonk@users.noreply.github.com>   (GPL-3.0-or-later)

Copyright (C) 2010 DSD Author (ISC)
Permission to use, copy, modify, and/or distribute this software for any purpose with or without fee is hereby granted,
provided that the above copyright notice and this permission notice appear in all copies.
THE SOFTWARE IS PROVIDED "AS IS" AND ISC DISCLAIMS ALL WARRANTIES WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL ISC BE LIABLE FOR ANY SPECIAL, DIRECT, INDIRECT, OR
CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF
CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
```

## EUMETSAT Public Wavelet Transform Decompression Library

The decompression of the wavelet-coded image segments of Elektro-L and Meteosat HRIT files (`Services/Satellite/EumetsatWavelet.cs`) is a C# port of
the library's decoder, as distributed with SatDump (`plugins/xrit_support/DecompWT`).

Copyright 2011-2019, European Organisation for the Exploitation of Meteorological Satellites (EUMETSAT).
Licensed under the Apache License, Version 2.0: http://www.apache.org/licenses/LICENSE-2.0
The files were rewritten in C#; the encoder, the lossless T.4 mode and the quality information are not included.

## SatDump: downlink table, frame synchroniser and CCSDS frame chain

`Services/Satellite/CcsdsLinks.g.cs` is generated from the pipeline descriptions of [SatDump](https://github.com/SatDump/SatDump) (GPL-3.0). The frame synchroniser,
the punctured patterns, the differential QPSK rule and the order of the processing steps in `Services/Satellite/CcsdsLinks.cs`, and the carrier handling in
`Services/Satellite/PmDemod.cs`, follow SatDump's `ccsds_conv_concat_decoder`, `ccsds_simple_psk_decoder`, `pm_demod` and `common/codings`. SDRCrew is GPL-3.0 as well.

The FengYun-3 frame chain (`FengYunDecoder.cs`), DVB-S (`DvbSDecoder.cs`), S-VISSR and GVAR (`Svissr.cs`, `Gvar.cs`), AX.25 and the FSK demodulator
(`SimpleLinks.cs`), the small raw formats and the OCM, MTVZA, KMSS, Kanopus-V and ORBCOMM S-band decoders (`RawLinks.cs`, `MeteorXBand.cs`, `Kanopus.cs`,
`DvbS2Links.cs`) and the pseudo-noise tables in `Sequences.g.cs` are C# ports of the corresponding SatDump modules and plugins (GPL-3.0).

`Services/Satellite/CcsdsLdpc.cs` builds the CCSDS LDPC matrices from the standard's tables as ported in SatDump from [ldpc-toolbox](https://github.com/daniestevez/ldpc-toolbox)
(D. Estévez, MIT / Apache-2.0). The symbol order of `Services/Satellite/CcsdsTurbo.cs` follows [deepspace-turbo](https://github.com/geeanlooca/deepspace-turbo) (MIT, © 2017 Gianluca Marcon).

## welle.io - https://github.com/AlbrechtL/welle.io

Used for: the DAB transmitter identification (`Services/Dab/DabTii.cs`), a C# port of its TII decoder, Copyright (C) 2018 Matthias P. Braendli,
GPL-2.0-or-later (used here under GPL-3.0).

## AbracaDABra - https://github.com/KejPi/AbracaDABra

Used for: DL Plus (title and artist), the MOT carousel and the programme information with station logos (`Services/Dab/DabPadHandler.cs`,
`Services/Dab/DabSpi.cs`), following its code.

MIT License

Copyright (c) 2019-2025 Petr Kopecký

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
