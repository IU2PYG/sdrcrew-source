# Alfa riservate: come funziona e cosa fare (Juri)

**Impostato (2026-11-17):** deposito privato `IU2PYG/sdrcrew-alpha` con le Releases attive; account di sola lettura `sdrcrew-testers` come collaboratore (permesso Lettura); token di rilascio `rilascio-sdrcrew-2` (solo `sdrcrew-alpha` e `sdrcrew-releases`, lettura e scrittura) nella variabile `CODEBERG_RELEASE_TOKEN`.

**Una cosa da fare una volta sola:** mettere la *chiave dei collaudatori* (il token di sola lettura di `sdrcrew-testers`) in una variabile d'ambiente, così `release.ps1` la scrive dentro l'installatore alfa e i collaudatori non digitano niente:
```powershell
[Environment]::SetEnvironmentVariable('SDRCREW_ALPHA_KEY', 'INCOLLA_QUI_LA_CHIAVE_TESTER', 'User')
```

**Per ogni alfa:**
```
.\tools\release.ps1 -Version 3.4.0-alpha.N -ReleaseNotes tools\release-notes-3.4.0-alpha.N.md
```
Carica nel deposito privato (e toglie le alfa vecchie). Gli aggiornamenti arrivano ai collaudatori da soli.

**Primo invio ai collaudatori:** una volta sola mandi il file `tools\Releases\SDRCrew-win-Setup.exe` (circa 150 MB) con un link privato (Drive, Mega, WeTransfer…; meglio con scadenza) più `tools\GUIDA_ALFA_TESTER.md`. Il file contiene la chiave (offuscata, non cifrata): trattalo come riservato. Dopo l'installazione non serve più mandare niente: ci pensano gli aggiornamenti.

**Se la chiave finisce in mani sbagliate:** su Codeberg, account `sdrcrew-testers`, *Impostazioni → Applicazioni*, cancella il token e creane uno nuovo, aggiorna `SDRCREW_ALPHA_KEY`, pubblica una nuova alfa e rimanda l'installatore: le installazioni vecchie smettono di vedere gli aggiornamenti. Il sorgente privato non è mai esposto (la chiave legge solo `sdrcrew-alpha`).
