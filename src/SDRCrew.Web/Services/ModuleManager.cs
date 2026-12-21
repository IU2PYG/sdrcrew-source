using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Acars;
using SDRCrew.Web.Services.Ais;
using SDRCrew.Web.Services.Aprs;
using SDRCrew.Web.Services.Dab;
using SDRCrew.Web.Services.Rtl433;
using SDRCrew.Web.Services.Pager;
using SDRCrew.Web.Services.Satellite;
using SDRCrew.Web.Services.Drm;
using SDRCrew.Web.Services.Hfdl;
using SDRCrew.Web.Services.Lora;
using SDRCrew.Web.Services.Sonde;
using SDRCrew.Web.Services.Vdl;
using SDRCrew.Web.Services.Scanner;

namespace SDRCrew.Web.Services
{
    // Top-level orchestrator: one long-lived engine instance per module kind, plus bookkeeping
    // of which RTL-SDR device index is currently in use by which module (a dongle has a single
    // tuner - it can only run one module at a time; two dongles let two modules run at once).
    public class ModuleManager
    {
        private readonly ConcurrentDictionary<int, ModuleKind> _deviceAssignments = new();

        public SpectrumEngine Spectrum { get; }
        // Same engine class as Spectrum (AM/USB/LSB/CW tuner, squelch, S-meter power - see SpectrumEngine), a second
        // instance so the "Onde corte" tab can hold its own dongle independently of the SDR/Panadapter tab, the way
        // Radio/DAB/Scanner/... each own their engine. One caveat: both instances publish waterfall rows on the same
        // "spectrum.row" SSE topic (EventBroadcaster has no per-instance namespacing) - harmless for the desktop tabs
        // (each subscribes to its own engine's C# event directly) but the standalone web Panadapter page would see
        // rows from whichever of the two dongles is running interleaved, if both run at once.
        public SpectrumEngine Shortwave { get; }
        // Third instance of the same engine for the Citizen Band tab (27 MHz), same rationale as Shortwave above.
        public SpectrumEngine CitizenBand { get; }
        public SpectrumEngine Milsat { get; }
        public SpectrumEngine Ham { get; }
        public AdsbEngine Adsb { get; }
        public AisEngine Ais { get; }
        public SDRCrew.Web.Services.Vor.VorEngine Vor { get; }
        public SDRCrew.Web.Services.Meteor.MeteorEngine Meteor { get; }
        public AcarsEngine Acars { get; }
        public AprsEngine Aprs { get; }
        public VdlEngine Vdl { get; }
        public PagerEngine Pager { get; }
        public SatelliteEngine Satellite { get; }
        public SondeEngine Sonde { get; }
        public LoraEngine Lora { get; }
        public HfdlEngine Hfdl { get; }
        public DrmEngine Drm { get; }
        public Rtl433Engine Rtl433 { get; }
        public AudioEngine Radio { get; }
        public DabEngine Dab { get; }
        public DabChannelScanner DabScanner { get; }
        public DigitalVoiceEngine DigitalVoice { get; }
        public DvChannelScanner DvScanner { get; }
        public DvFrequencySweepScanner DvFreqScanner { get; }
        public ScannerEngine Scanner { get; }

        public ModuleManager(EventBroadcaster broadcaster, DmrUserDirectory dmrUsers)
        {
            Spectrum = new SpectrumEngine(broadcaster);
            Shortwave = new SpectrumEngine(broadcaster);
            CitizenBand = new SpectrumEngine(broadcaster);
            Milsat = new SpectrumEngine(broadcaster);
            Ham = new SpectrumEngine(broadcaster);
            Adsb = new AdsbEngine(broadcaster);
            Ais = new AisEngine();
            Vor = new SDRCrew.Web.Services.Vor.VorEngine();
            Meteor = new SDRCrew.Web.Services.Meteor.MeteorEngine();
            Acars = new AcarsEngine();
            Aprs = new AprsEngine();
            Vdl = new VdlEngine();
            Pager = new PagerEngine();
            Satellite = new SatelliteEngine();
            Sonde = new SondeEngine();
            Lora = new LoraEngine();
            Hfdl = new HfdlEngine();
            Drm = new DrmEngine();
            Satellite.Attach(id => { Claim(id, ModuleKind.Satellite); return Task.CompletedTask; }, id => Release(id));
            Satellite.StartWatcher();
            Rtl433 = new Rtl433Engine(broadcaster);
            Radio = new AudioEngine();
            Dab = new DabEngine(broadcaster);
            DabScanner = new DabChannelScanner(new DabSettingsStore());
            DigitalVoice = new DigitalVoiceEngine(broadcaster, dmrUsers);
            DvScanner = new DvChannelScanner(broadcaster, dmrUsers);
            DvFreqScanner = new DvFrequencySweepScanner(broadcaster, dmrUsers);
            Scanner = new ScannerEngine();
        }

        public async Task StartSpectrumAsync(int deviceIndex, long centerFrequencyHz, DemodMode audioMode)
        {
            Claim(deviceIndex, ModuleKind.Spectrum);
            Spectrum.SetAudioMode(audioMode);
            try { await Spectrum.StartAsync(deviceIndex, centerFrequencyHz); }
            catch { Release(deviceIndex); throw; }
        }

        // Plays an IQ recording instead of reading the dongle: no device is claimed.
        public void StartSpectrumFromFile(string path, long tuneFrequencyHz, DemodMode audioMode)
        {
            Spectrum.SetAudioMode(audioMode);
            Spectrum.StartFile(path, tuneFrequencyHz);
        }

        public void StopSpectrum()
        {
            var wasFile = Spectrum.IsFilePlayback;
            Spectrum.Stop();
            if (!wasFile) Release(Spectrum.DeviceIndex);
        }

        public void RetuneSpectrum(long centerFrequencyHz) => Spectrum.Retune(centerFrequencyHz);
        public void SetSpectrumAudioMode(DemodMode mode) => Spectrum.SetAudioMode(mode);

        public async Task StartShortwaveAsync(int deviceIndex, long centerFrequencyHz, DemodMode audioMode)
        {
            Claim(deviceIndex, ModuleKind.Shortwave);
            Shortwave.SetAudioMode(audioMode);
            try { await Shortwave.StartAsync(deviceIndex, centerFrequencyHz); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopShortwave()
        {
            Shortwave.Stop();
            Release(Shortwave.DeviceIndex);
        }

        public void RetuneShortwave(long centerFrequencyHz) => Shortwave.Retune(centerFrequencyHz);
        public void SetShortwaveAudioMode(DemodMode mode) => Shortwave.SetAudioMode(mode);

        public async Task StartCitizenBandAsync(int deviceIndex, long centerFrequencyHz, DemodMode audioMode)
        {
            Claim(deviceIndex, ModuleKind.CitizenBand);
            CitizenBand.SetAudioMode(audioMode);
            try { await CitizenBand.StartAsync(deviceIndex, centerFrequencyHz); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopCitizenBand()
        {
            CitizenBand.Stop();
            Release(CitizenBand.DeviceIndex);
        }

        public void RetuneCitizenBand(long centerFrequencyHz) => CitizenBand.Retune(centerFrequencyHz);
        public void SetCitizenBandAudioMode(DemodMode mode) => CitizenBand.SetAudioMode(mode);

        public async Task StartMilsatAsync(int deviceIndex, long centerFrequencyHz, DemodMode audioMode)
        {
            Claim(deviceIndex, ModuleKind.Milsat);
            Milsat.SetAudioMode(audioMode);
            try { await Milsat.StartAsync(deviceIndex, centerFrequencyHz); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopMilsat()
        {
            Milsat.Stop();
            Release(Milsat.DeviceIndex);
        }

        public void RetuneMilsat(long centerFrequencyHz) => Milsat.Retune(centerFrequencyHz);
        public void SetMilsatAudioMode(DemodMode mode) => Milsat.SetAudioMode(mode);

        public async Task StartHamAsync(int deviceIndex, long centerFrequencyHz, DemodMode audioMode)
        {
            Claim(deviceIndex, ModuleKind.Ham);
            Ham.SetAudioMode(audioMode);
            try { await Ham.StartAsync(deviceIndex, centerFrequencyHz); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopHam()
        {
            Ham.Stop();
            Release(Ham.DeviceIndex);
        }

        public void RetuneHam(long centerFrequencyHz) => Ham.Retune(centerFrequencyHz);
        public void SetHamAudioMode(DemodMode mode) => Ham.SetAudioMode(mode);

        public async Task StartAdsbAsync(int deviceIndex, int sbsPort)
        {
            Claim(deviceIndex, ModuleKind.Adsb);
            try { await Adsb.StartAsync(deviceIndex, sbsPort); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopAdsb()
        {
            Adsb.Stop();
            Release(Adsb.DeviceIndex);
        }

        public async Task StartAisAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Ais);
            try { await Ais.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopAis()
        {
            Ais.Stop();
            Release(Ais.DeviceIndex);
        }

        public async Task StartVorAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Vor);
            try { await Vor.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopVor()
        {
            Vor.Stop();
            Release(Vor.DeviceIndex);
        }

        public async Task StartMeteorAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Meteor);
            try { await Meteor.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopMeteor()
        {
            Meteor.Stop();
            Release(Meteor.DeviceIndex);
        }

        public async Task StartAcarsAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Acars);
            try { await Acars.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopAcars()
        {
            Acars.Stop();
            Release(Acars.DeviceIndex);
        }

        public async Task StartAprsAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Aprs);
            try { await Aprs.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopAprs()
        {
            Aprs.Stop();
            Release(Aprs.DeviceIndex);
        }

        public async Task StartVdlAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Vdl2);
            try { await Vdl.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public async Task StartPagerAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Pager);
            try { await Pager.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public async Task StartSondeAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Sonde);
            try { await Sonde.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public async Task StartLoraAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Lora);
            try { await Lora.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public async Task StartHfdlAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Hfdl);
            try { await Hfdl.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public async Task StartDrmAsync(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Drm);
            try { await Drm.StartAsync(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopDrm()
        {
            Drm.Stop();
            Release(Drm.DeviceIndex);
        }

        public void StopHfdl()
        {
            Hfdl.Stop();
            Release(Hfdl.DeviceIndex);
        }

        public void StopLora()
        {
            Lora.Stop();
            Release(Lora.DeviceIndex);
        }

        public void StopSonde()
        {
            Sonde.Stop();
            Release(Sonde.DeviceIndex);
        }

        public void StopPager()
        {
            Pager.Stop();
            Release(Pager.DeviceIndex);
        }

        public void StopVdl()
        {
            Vdl.Stop();
            Release(Vdl.DeviceIndex);
        }

        public async Task StartRtl433Async(int deviceIndex, Rtl433CaptureMode mode = Rtl433CaptureMode.Monitor, string? frequency = null)
        {
            Claim(deviceIndex, ModuleKind.Rtl433);
            try { await Rtl433.StartAsync(deviceIndex, mode, frequency); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopRtl433()
        {
            Rtl433.Stop();
            Release(Rtl433.DeviceIndex);
        }

        public async Task StartRadioAsync(int deviceIndex, DemodMode mode, long frequencyHz)
        {
            Claim(deviceIndex, ModuleKind.Radio);
            try { await Radio.StartAsync(deviceIndex, mode, frequencyHz); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopRadio()
        {
            Radio.Stop();
            Release(Radio.DeviceIndex);
        }

        public void RetuneRadio(DemodMode mode, long frequencyHz) => Radio.Retune(mode, frequencyHz);

        public async Task StartDabAsync(int deviceIndex, long centerFrequencyHz, string channelLabel, int seedPpmCorrection = 0,
            bool gainAuto = false, int gainTenthsDb = 496, bool rtlAgc = false, int tuneOffsetHz = 0)
        {
            Claim(deviceIndex, ModuleKind.Dab);
            Dab.TuneOffsetHz = tuneOffsetHz;
            try { await Dab.StartAsync(deviceIndex, centerFrequencyHz, channelLabel, seedPpmCorrection, gainAuto, gainTenthsDb, rtlAgc); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopDab()
        {
            Dab.Stop();
            Release(Dab.DeviceIndex);
        }

        // Stops the "Prima sintonizzazione" sweep. It shares the Dab claim kind - the sweep and a real DAB decode both
        // need exclusive use of the dongle for DAB purposes, so they can't run concurrently.
        public void StopDabScan()
        {
            DabScanner.Stop();
            Release(DabScanner.DeviceIndex);
        }

        public void StartDabCalibrate(int deviceIndex)
        {
            Claim(deviceIndex, ModuleKind.Dab);
            try { DabScanner.StartCalibrate(deviceIndex); }
            catch { Release(deviceIndex); throw; }
        }

        public async Task StartDigitalVoiceAsync(int deviceIndex, long frequencyHz, int gain, int ppmError)
        {
            Claim(deviceIndex, ModuleKind.DigitalVoice);
            try { await DigitalVoice.StartAsync(deviceIndex, frequencyHz, gain, ppmError); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopDigitalVoice()
        {
            DigitalVoice.Stop();
            Release(DigitalVoice.DeviceIndex);
        }

        // Shares the DigitalVoice claim kind - a repeater scan and a real Voce digitale session
        // both need exclusive use of the dongle, same reasoning as DabScanner sharing Dab's kind.
        public void StartDvScan(int deviceIndex, int gain = 0, int ppmError = DvProbe.SeedPpmCorrection)
        {
            Claim(deviceIndex, ModuleKind.DigitalVoice);
            try { DvScanner.Start(deviceIndex, gain, ppmError); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopDvScan()
        {
            DvScanner.Stop();
            Release(DvScanner.DeviceIndex);
        }

        // Same DigitalVoice claim kind again - a raw frequency sweep is just another exclusive
        // use of the dongle for digital-voice purposes, mutually exclusive with the other two.
        public void StartDvFreqScan(int deviceIndex, long startFreqHz, long endFreqHz, long stepHz, int gain = 0, int ppmError = DvProbe.SeedPpmCorrection)
        {
            Claim(deviceIndex, ModuleKind.DigitalVoice);
            try { DvFreqScanner.Start(deviceIndex, startFreqHz, endFreqHz, stepHz, gain, ppmError); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopDvFreqScan()
        {
            DvFreqScanner.Stop();
            Release(DvFreqScanner.DeviceIndex);
        }

        public async Task StartScannerAsync(int deviceIndex, IReadOnlyList<ScanTarget> targets, bool gainAuto, int gainDb, int ppmError,
            bool rtlAgc, bool offsetTuning, int directSamplingMode, bool toneScan = false)
        {
            Claim(deviceIndex, ModuleKind.Scanner);
            try { await Scanner.StartAsync(deviceIndex, targets, gainAuto, gainDb, ppmError, rtlAgc, offsetTuning, directSamplingMode, toneScan); }
            catch { Release(deviceIndex); throw; }
        }

        public void StopScanner()
        {
            Scanner.Stop();
            Release(Scanner.DeviceIndex);
        }

        // Stops every module and releases all device claims - used when the app shuts down so no child
        // process (dsd-neo, rtl_433, ffmpeg...) is left running after the window closes.
        public void StopAll()
        {
            void Safe(Action a) { try { a(); } catch { /* shutting down anyway */ } }
            Safe(() => Spectrum.Stop());
            Safe(() => Shortwave.Stop());
            Safe(() => CitizenBand.Stop());
            Safe(() => Milsat.Stop());
            Safe(() => Ham.Stop());
            Safe(() => Adsb.Stop());
            Safe(() => Ais.Stop());
            Safe(() => Acars.Stop());
            Safe(() => Aprs.Stop());
            Safe(() => Vdl.Stop());
            Safe(() => Pager.Stop());
            Safe(() => Sonde.Stop());
            Safe(() => Lora.Stop());
            Safe(() => Hfdl.Stop());
            Safe(() => Drm.Stop());
            Safe(() => { Satellite.Disarm(); Satellite.StopRecording(); });
            Safe(() => Rtl433.Stop());
            Safe(() => Radio.Stop());
            Safe(() => Dab.Stop());
            Safe(() => DabScanner.Stop());
            Safe(() => DigitalVoice.Stop());
            Safe(() => DvScanner.Stop());
            Safe(() => DvFreqScanner.Stop());
            Safe(() => Scanner.Stop());
            _deviceAssignments.Clear();
        }

        public Dictionary<int, ModuleKind> GetAssignments()
        {
            ReconcileStaleClaims();
            return new Dictionary<int, ModuleKind>(_deviceAssignments);
        }

        /// <summary>The dongle a module is streaming from right now (its engine is running), or -1. Read straight from the engines,
        /// not from the claims table: GetAssignments() reconciles claims and would drop one that is still being started.</summary>
        public int ActiveDevice(ModuleKind kind)
        {
            int Pick(bool running, int index) => running ? index : -1;
            return kind switch
            {
                ModuleKind.Spectrum => Pick(Spectrum.IsRunning, Spectrum.DeviceIndex),
                ModuleKind.Adsb => Pick(Adsb.IsRunning, Adsb.DeviceIndex),
                ModuleKind.Ais => Pick(Ais.IsRunning, Ais.DeviceIndex),
                ModuleKind.Vor => Pick(Vor.IsRunning, Vor.DeviceIndex),
                ModuleKind.Meteor => Pick(Meteor.IsRunning, Meteor.DeviceIndex),
                ModuleKind.Acars => Pick(Acars.IsRunning, Acars.DeviceIndex),
                ModuleKind.Aprs => Pick(Aprs.IsRunning, Aprs.DeviceIndex),
                ModuleKind.Vdl2 => Pick(Vdl.IsRunning, Vdl.DeviceIndex),
                ModuleKind.Pager => Pick(Pager.IsRunning, Pager.DeviceIndex),
                ModuleKind.Sonde => Pick(Sonde.IsRunning, Sonde.DeviceIndex),
                ModuleKind.Lora => Pick(Lora.IsRunning, Lora.DeviceIndex),
                ModuleKind.Hfdl => Pick(Hfdl.IsRunning, Hfdl.DeviceIndex),
                ModuleKind.Drm => Pick(Drm.IsRunning, Drm.DeviceIndex),
                ModuleKind.Satellite => Pick(Satellite.IsRecording, Satellite.DeviceIndex),
                ModuleKind.Rtl433 => Pick(Rtl433.IsRunning, Rtl433.DeviceIndex),
                ModuleKind.Radio => Pick(Radio.IsRunning, Radio.DeviceIndex),
                ModuleKind.Dab => Dab.IsRunning ? Dab.DeviceIndex : DabScanner.IsRunning ? DabScanner.DeviceIndex : -1,
                ModuleKind.DigitalVoice => DigitalVoice.IsRunning ? DigitalVoice.DeviceIndex : DvScanner.IsRunning ? DvScanner.DeviceIndex
                                           : DvFreqScanner.IsRunning ? DvFreqScanner.DeviceIndex : -1,
                ModuleKind.Scanner => Pick(Scanner.IsRunning, Scanner.DeviceIndex),
                ModuleKind.Shortwave => Pick(Shortwave.IsRunning, Shortwave.DeviceIndex),
                ModuleKind.CitizenBand => Pick(CitizenBand.IsRunning, CitizenBand.DeviceIndex),
                ModuleKind.Milsat => Pick(Milsat.IsRunning, Milsat.DeviceIndex),
                ModuleKind.Ham => Pick(Ham.IsRunning, Ham.DeviceIndex),
                _ => _outside.TryGetValue(kind, out var o) ? o.Active() : -1,
            };
        }

        // A claimed device is only really "busy" while its engine's child process is alive.
        // If that process dies on its own (device unplugged, driver error, crash) without
        // going through Stop*(), the claim would otherwise stay stuck forever - nothing else
        // ever calls Release() in that case. Re-checked before every Claim() and status read.
        private void ReconcileStaleClaims()
        {
            foreach (var kv in _deviceAssignments)
            {
                var stillRunning = kv.Value switch
                {
                    ModuleKind.Spectrum => Spectrum.IsRunning && Spectrum.DeviceIndex == kv.Key,
                    ModuleKind.Adsb => Adsb.IsRunning && Adsb.DeviceIndex == kv.Key,
                    ModuleKind.Ais => Ais.IsRunning && Ais.DeviceIndex == kv.Key,
                    ModuleKind.Vor => Vor.IsRunning && Vor.DeviceIndex == kv.Key,
                    ModuleKind.Meteor => Meteor.IsRunning && Meteor.DeviceIndex == kv.Key,
                    ModuleKind.Acars => Acars.IsRunning && Acars.DeviceIndex == kv.Key,
                    ModuleKind.Aprs => Aprs.IsRunning && Aprs.DeviceIndex == kv.Key,
                    ModuleKind.Vdl2 => Vdl.IsRunning && Vdl.DeviceIndex == kv.Key,
                    ModuleKind.Pager => Pager.IsRunning && Pager.DeviceIndex == kv.Key,
                    ModuleKind.Sonde => Sonde.IsRunning && Sonde.DeviceIndex == kv.Key,
                    ModuleKind.Lora => Lora.IsRunning && Lora.DeviceIndex == kv.Key,
                    ModuleKind.Hfdl => Hfdl.IsRunning && Hfdl.DeviceIndex == kv.Key,
                    ModuleKind.Drm => Drm.IsRunning && Drm.DeviceIndex == kv.Key,
                    ModuleKind.Satellite => Satellite.IsRecording && Satellite.DeviceIndex == kv.Key,
                    ModuleKind.Rtl433 => Rtl433.IsRunning && Rtl433.DeviceIndex == kv.Key,
                    ModuleKind.Radio => Radio.IsRunning && Radio.DeviceIndex == kv.Key,
                    ModuleKind.Dab => (Dab.IsRunning && Dab.DeviceIndex == kv.Key) ||
                                       (DabScanner.IsRunning && DabScanner.DeviceIndex == kv.Key),
                    ModuleKind.DigitalVoice => (DigitalVoice.IsRunning && DigitalVoice.DeviceIndex == kv.Key) ||
                                                (DvScanner.IsRunning && DvScanner.DeviceIndex == kv.Key) ||
                                                (DvFreqScanner.IsRunning && DvFreqScanner.DeviceIndex == kv.Key),
                    ModuleKind.Scanner => Scanner.IsRunning && Scanner.DeviceIndex == kv.Key,
                    ModuleKind.Shortwave => Shortwave.IsRunning && Shortwave.DeviceIndex == kv.Key,
                    ModuleKind.CitizenBand => CitizenBand.IsRunning && CitizenBand.DeviceIndex == kv.Key,
                    ModuleKind.Milsat => Milsat.IsRunning && Milsat.DeviceIndex == kv.Key,
                    ModuleKind.Ham => Ham.IsRunning && Ham.DeviceIndex == kv.Key,
                    _ => _outside.TryGetValue(kv.Value, out var o) && o.Active() == kv.Key,
                };
                if (!stillRunning) _deviceAssignments.TryRemove(kv.Key, out _);
            }
        }

        /// <summary>
        /// Asked when a module wants a dongle another module is using: (device, current holder, requester) -> true to stop the
        /// holder and give the dongle to the requester. The desktop app shows a yes/no question; left null, the claim just fails.
        /// </summary>
        public Func<int, ModuleKind, ModuleKind, bool>? ResolveBusyDevice { get; set; }

        /// <summary>Stops whatever the given module is doing (live reception, scans, recording).</summary>
        public void StopModule(ModuleKind kind)
        {
            switch (kind)
            {
                case ModuleKind.Spectrum: StopSpectrum(); break;
                case ModuleKind.Shortwave: StopShortwave(); break;
                case ModuleKind.CitizenBand: StopCitizenBand(); break;
                case ModuleKind.Milsat: StopMilsat(); break;
                case ModuleKind.Ham: StopHam(); break;
                case ModuleKind.Adsb: StopAdsb(); break;
                case ModuleKind.Ais: StopAis(); break;
                case ModuleKind.Vor: StopVor(); break;
                case ModuleKind.Meteor: StopMeteor(); break;
                case ModuleKind.Acars: StopAcars(); break;
                case ModuleKind.Aprs: StopAprs(); break;
                case ModuleKind.Vdl2: StopVdl(); break;
                case ModuleKind.Pager: StopPager(); break;
                case ModuleKind.Sonde: StopSonde(); break;
                case ModuleKind.Lora: StopLora(); break;
                case ModuleKind.Hfdl: StopHfdl(); break;
                case ModuleKind.Drm: StopDrm(); break;
                case ModuleKind.Satellite: Satellite.Disarm(); Satellite.StopRecording(); break;
                case ModuleKind.Rtl433: StopRtl433(); break;
                case ModuleKind.Radio: StopRadio(); break;
                case ModuleKind.Dab: StopDab(); StopDabScan(); break;
                case ModuleKind.DigitalVoice: StopDigitalVoice(); StopDvScan(); StopDvFreqScan(); break;
                case ModuleKind.Scanner: StopScanner(); break;
                default: if (_outside.TryGetValue(kind, out var o)) o.Stop(); break;
            }
        }

        // Modules whose engine lives in their own tab (TETRA): they say which dongle they use right now and how to stop them,
        // so that another tab asking for the same dongle gets the usual question instead of a silent wait.
        private readonly ConcurrentDictionary<ModuleKind, (Func<int> Active, Action Stop)> _outside = new();
        public void RegisterOutside(ModuleKind kind, Func<int> activeDevice, Action stop) => _outside[kind] = (activeDevice, stop);
        public void ClaimOutside(int deviceIndex, ModuleKind kind) => Claim(deviceIndex, kind);
        public void ReleaseOutside(int deviceIndex, ModuleKind kind) => _deviceAssignments.TryRemove(new KeyValuePair<int, ModuleKind>(deviceIndex, kind));

        private void Claim(int deviceIndex, ModuleKind kind)
        {
            ReconcileStaleClaims();
            if (_deviceAssignments.TryGetValue(deviceIndex, out var holder) && holder != kind && kind != ModuleKind.Satellite // the satellite auto-arm runs unattended: never pop a question for it
                && ResolveBusyDevice is { } ask && ask(deviceIndex, holder, kind))
            {
                try { StopModule(holder); } catch { /* it is being replaced anyway */ }
                _deviceAssignments.TryRemove(deviceIndex, out _);
            }
            if (!_deviceAssignments.TryAdd(deviceIndex, kind))
                throw new InvalidOperationException(
                    Loc.T($"Il dongle {deviceIndex} è già in uso da un altro modulo ({_deviceAssignments[deviceIndex]}).", $"The dongle {deviceIndex} is already in use by another module ({_deviceAssignments[deviceIndex]})."));
        }

        private void Release(int deviceIndex) => _deviceAssignments.TryRemove(deviceIndex, out _);
    }
}
