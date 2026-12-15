// js8cli: decode one JS8 period from a 12 kHz mono 16-bit WAV file and print the decoded frames.
// Built from the JS8Call-improved decoder (GPL-3): same pattern as its tools/tracking_diag.cpp harness.
//   js8cli <file.wav> <submodes: letters from ABCEI, default A> [low_hz high_hz]
// Output, one line per frame:  <snr> <dt> <freq> <mode letter> <type> <quality> <12-char data>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <cstdlib>
#include <fstream>
#include <iostream>
#include <mutex>
#include <string>
#include <vector>

#include <QCoreApplication>
#include <QEventLoop>
#include <QLoggingCategory>
#include <QThread>

#include "JS8_Include/commons.h"
#include "JS8_Mode/JS8.h"
#include "JS8_Mode/DecodedText.h"
#include <JS8_Main/Varicode.h>

struct dec_data dec_data;
struct specData specData;
std::mutex fftw_mutex;

Q_LOGGING_CATEGORY(decoder_js8, "decoder.js8", QtWarningMsg)

#include "../JS8_Mode/JS8.cpp"

static bool read_wav(const char *path, std::vector<int16_t> &out) {
    std::ifstream f(path, std::ios::binary);
    if (!f) return false;
    std::vector<char> raw((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    if (raw.size() < 44) return false;
    // find the "data" chunk
    size_t pos = 12;
    while (pos + 8 <= raw.size()) {
        uint32_t len; std::memcpy(&len, &raw[pos + 4], 4);
        if (std::memcmp(&raw[pos], "data", 4) == 0) {
            size_t n = std::min<size_t>(len, raw.size() - pos - 8) / 2;
            out.resize(n);
            std::memcpy(out.data(), &raw[pos + 8], n * 2);
            return true;
        }
        pos += 8 + len + (len & 1);
    }
    return false;
}

// --synth out.wav [snr_db]: writes a 15 s JS8A test frame (message "TESTTEST1234" at 1000 Hz) with white noise
static int synth(const char *path, double snrDb) {
    int tones[NN] = {};
    JS8::encode(0, JS8::Costas::array(ModeA::NCOSTAS), "TESTTEST1234", tones);
    constexpr double fs = 12000.0, baud = fs / ModeA::NSPS, f0 = 1000.0;
    std::vector<float> x(15 * 12000, 0.0f);
    double snrLin = std::pow(10.0, snrDb / 10.0), noiseVar = 1.0 / snrLin;
    unsigned long long st = 88172645463325252ULL;
    auto rnd = [&]() { st ^= st << 13; st ^= st >> 7; st ^= st << 17; return (st >> 11) * (1.0 / 9007199254740992.0); };
    auto gauss = [&]() { double u = std::max(rnd(), 1e-12), v = rnd(); return std::sqrt(-2 * std::log(u)) * std::cos(2 * M_PI * v); };
    size_t start = 6000;   // 0.5 s into the period
    double phase = 0;
    for (int sym = 0; sym < NN; ++sym)
        for (int n = 0; n < ModeA::NSPS; ++n) {
            size_t idx = start + sym * ModeA::NSPS + n;
            double f = f0 + tones[sym] * baud;
            phase += 2 * M_PI * f / fs;
            if (idx < x.size()) x[idx] = (float)std::cos(phase);
        }
    for (auto &v : x) v += (float)(gauss() * std::sqrt(noiseVar));
    std::vector<int16_t> pcm(x.size());
    for (size_t i = 0; i < x.size(); ++i) pcm[i] = (int16_t)std::lround(std::max(-1.0f, std::min(1.0f, x[i] * 0.2f)) * 32767);
    std::ofstream f(path, std::ios::binary);
    uint32_t dl = pcm.size() * 2, rate = 12000, br = 24000, riff = 36 + dl; uint16_t one = 1, two = 2, bits = 16; uint32_t sixteen = 16;
    f.write("RIFF", 4); f.write((char *)&riff, 4); f.write("WAVEfmt ", 8); f.write((char *)&sixteen, 4); f.write((char *)&one, 2); f.write((char *)&one, 2);
    f.write((char *)&rate, 4); f.write((char *)&br, 4); f.write((char *)&two, 2); f.write((char *)&bits, 2); f.write("data", 4); f.write((char *)&dl, 4);
    f.write((char *)pcm.data(), dl);
    return 0;
}

int main(int argc, char **argv) {
    if (argc > 2 && std::strcmp(argv[1], "--synth") == 0) return synth(argv[2], argc > 3 ? std::atof(argv[3]) : 0.0);
    if (argc < 2) { std::fprintf(stderr, "usage: js8cli file.wav [submodes ABCEI] [low_hz high_hz]\n"); return 2; }
    QCoreApplication app(argc, argv);
    std::vector<int16_t> samples;
    if (!read_wav(argv[1], samples)) { std::fprintf(stderr, "cannot read %s\n", argv[1]); return 2; }
    std::string modes = argc > 2 ? argv[2] : "A";
    int fa = argc > 4 ? std::atoi(argv[3]) : 200, fb = argc > 4 ? std::atoi(argv[4]) : 3500;

    auto const count = std::min<std::size_t>(samples.size(), JS8_RX_SAMPLE_SIZE);
    std::memset(dec_data.d2, 0, sizeof(dec_data.d2));
    std::memcpy(dec_data.d2, samples.data(), count * sizeof(int16_t));
    dec_data.params.kin = static_cast<int>(count);
    dec_data.params.nsubmodes = 0;
    dec_data.params.kposA = dec_data.params.kposB = dec_data.params.kposC = dec_data.params.kposE = dec_data.params.kposI = 0;
    dec_data.params.kszA = dec_data.params.kszB = dec_data.params.kszC = dec_data.params.kszE = dec_data.params.kszI = 0;
    for (char c : modes) {
        int sz = static_cast<int>(count);
        switch (c) {
        case 'A': dec_data.params.nsubmodes |= 1 << 0; dec_data.params.kszA = sz; break;
        case 'B': dec_data.params.nsubmodes |= 1 << 1; dec_data.params.kszB = sz; break;
        case 'C': dec_data.params.nsubmodes |= 1 << 2; dec_data.params.kszC = sz; break;
        case 'E': dec_data.params.nsubmodes |= 1 << 3; dec_data.params.kszE = sz; break;
        case 'I': dec_data.params.nsubmodes |= 1 << 4; dec_data.params.kszI = sz; break;
        }
    }
    dec_data.params.nfa = fa;
    dec_data.params.nfb = fb;
    dec_data.params.nfqso = (fa + fb) / 2;
    dec_data.params.syncStats = false;
    dec_data.params.newdat = true;
    dec_data.params.nutc = code_time(0, 0, 0);

    JS8::Decoder decoder;
    QEventLoop loop;
    QObject::connect(&decoder, &JS8::Decoder::decodeEvent, [&loop](JS8::Event::Variant const &ev) {
        if (auto d = std::get_if<JS8::Event::Decoded>(&ev)) {
            static const char letters[] = "ABCEI";
            int idx = d->mode >= 0 && d->mode < 5 ? d->mode : 0;
            // d->mode is the Varicode submode id (0=A normal, 1=B fast, 2=C turbo, 4=E slow, 8=I ultra)
            char mc = d->mode == 0 ? 'A' : d->mode == 1 ? 'B' : d->mode == 2 ? 'C' : d->mode == 4 ? 'E' : d->mode == 8 ? 'I' : letters[idx];
            DecodedText dt(*d);
            std::printf("%d %.1f %.1f %c %d %.2f %s | %s\n", d->snr, d->xdt, d->frequency, mc, d->type, d->quality, d->data.c_str(), dt.message().trimmed().toUtf8().constData());
            std::fflush(stdout);
        } else if (std::get_if<JS8::Event::DecodeFinished>(&ev)) {
            loop.quit();
        }
    });
    decoder.start(QThread::NormalPriority);
    QMetaObject::invokeMethod(&decoder, "decode", Qt::QueuedConnection);
    loop.exec();
    decoder.quit();
    return 0;
}
