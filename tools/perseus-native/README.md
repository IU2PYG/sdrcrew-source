# libperseus-sdr per SDRCrew

`libperseus-sdr.dll` e' la libreria aperta di Microtelecom (https://github.com/Microtelecom/libperseus-sdr, commit c2c95da, LGPL-2.1 o successiva,
vedi `src/COPYING.LESSER` e `src/AUTHORS`) compilata a 64 bit per Windows. Firmware del chip USB e immagini FPGA sono dentro la DLL (file `src/fpga/*.rbs`
e `src/perseus24v41_512.c`, tutti dal repository originale). Parla con la scheda tramite `libusb-1.0.dll` (LGPL-2.1, https://libusb.info, copia di PothosSDR
2021.07.25: licenza in `tools/soapysdr/licenses/libusb`), cioe' con il driver WinUSB.

SDRCrew la carica da `perseus\` (vedi `Services/Perseus/`) e quindi per il Perseus non servono ne' il plugin ExtIO, ne' `perseususb.dll`, ne' il programma a 32 bit,
ne' la licenza V5: basta che la scheda sia legata a WinUSB (il driver del software Perseus V5 lo fa; altrimenti Zadig).

## Modifiche al sorgente originale
- `perseus-sdr.c`, `perseus_firmware_download`: `libusb_get_device_list(NULL, ...)` -> `libusb_get_device_list(g_libusb_context, ...)`
  (la libreria apre un contesto proprio con `libusb_init(&g_libusb_context)`: dopo il caricamento del firmware cercava il Perseus in un contesto mai inizializzato).
- `perseus-sdr.c`, `perseus_firmware_download`: se `perseus_open` ritiene il firmware gia' caricato (clear-halt riuscito sui tre endpoint) ma la lettura
  dell'EEPROM fallisce, il firmware viene scaricato di nuovo invece di dare "failed to read device eeprom" (firmware rimasto in uno stato vecchio da una
  sessione precedente o da un altro programma; errore visto da un amico di Juri con SDRCrew 2.9.1). Provato solo che la DLL si carica: mai con un Perseus vero.
- `fpga_data.c` e' generato da `generate_fpga_code.sh fpga` (script originale).

## Come ricompilare (MSYS2 mingw64, libusb e intestazioni di PothosSDR)
```
cd tools/perseus-native/src
bash generate_fpga_code.sh fpga > fpga_data.c
gcc -shared -O2 -static-libgcc -DHAVE_LIBUSB_STRERROR=1 -I. -I"C:/Program Files/PothosSDR/include" -o ../libperseus-sdr.dll \
    perseus-sdr.c perseuserr.c perseusfx2.c perseus-in.c fpga_data.c "C:/Program Files/PothosSDR/bin/libusb-1.0.dll"
```

## Prove senza la scheda
`fake_libperseus.c` e' una DLL finta con le stesse funzioni (una portante a 7,150 MHz in 24 bit): serve a provare `PerseusServer` (sintonia, cambio di velocita',
attenuatore, errori). Mai provato con un Perseus vero.
