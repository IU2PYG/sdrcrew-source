// Reference OFDM transmitter: the transmit path of fldigi 4.1.23 psk.cxx (GPL-3, Dave Freese W1HKJ / KL4YFD), logic copied as it is,
// the GUI/sound-card plumbing removed. Usage: ofdmtx <mode 88..92> <centre Hz> "text" out.wav [pilot_dB|none]
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>
#include <complex>
#include <vector>
#include <string>
#include "viterbi.h"
#include "interleave.h"
#include "mfskvaricode.h"

typedef std::complex<double> cmplx;
#define TWOPI (2.0 * M_PI)
#define MAX_CARRIERS 32

#define K11 11
#define K11_POLY1 03073
#define K11_POLY2 02365
#define K13 13
#define K13_POLY1 016461
#define K13_POLY2 012767
#define THOR_K15 15
#define K15_POLY1 044735
#define K15_POLY2 063057

static cmplx graymapped_8psk_pos[] = {
	cmplx(1.0, 0.0), cmplx(0.7071, 0.7071), cmplx(-0.7071, 0.7071), cmplx(0.0, 1.0),
	cmplx(0.7071, -0.7071), cmplx(0.0, -1.0), cmplx(-1.0, 0.0), cmplx(-0.7071, -0.7071) };
static cmplx graymapped_xpsk_pos[] = { cmplx(0.7071, 0.7071), cmplx(-0.7071, 0.7071), cmplx(0.7071, -0.7071), cmplx(-0.7071, -0.7071) };

#define SVP_MASK 0xF
#define SVP_COUNT (SVP_MASK + 1)
static cmplx sym_vec_pos[SVP_COUNT] = {
	cmplx(-1.0, 0.0), cmplx(-0.9238, -0.3826), cmplx(-0.7071, -0.7071), cmplx(-0.3826, -0.9238),
	cmplx(0.0, -1.0), cmplx(0.3826, -0.9238), cmplx(0.7071, -0.7071), cmplx(0.9238, -0.3826),
	cmplx(1.0, 0.0), cmplx(0.9238, 0.3826), cmplx(0.7071, 0.7071), cmplx(0.3826, 0.9238),
	cmplx(0.0, 1.0), cmplx(-0.3826, 0.9238), cmplx(-0.7071, 0.7071), cmplx(-0.9238, 0.3826) };

enum { M500F = 88, M750F = 89, M2000F = 90, M2000 = 91, M3500 = 92 };

struct Psk {
	int mode;
	int symbollen = 0, numcarriers = 1, idepth = 2, flushlength = 0, dcdbits = 0, symbits = 1;
	double separation = 2.0, samplerate = 16000;
	bool _xpsk = false, _8psk = false, _16psk = false, _qpsk = false, _pskr = false, _disablefec = false, _puncturing = false, vestigial = false, reverse = false;
	double sc_bw = 0, inter_carrier = 0;
	double *tx_shape = nullptr;
	encoder *enc = nullptr; interleave *Txinlv = nullptr;
	cmplx prevsymbol[MAX_CARRIERS]; double phaseacc[MAX_CARRIERS]; int txsymbols[MAX_CARRIERS];
	int symbols = 0; unsigned int bitshreg = 0; double vphase = 0, maxamp = 0; double outbuf[4096];
	double txfreq = 1500; double pilot_db = -30; bool pilot = false;
	std::vector<double> audio;

	Psk(int m, double f) : mode(m), txfreq(f) {
		switch (mode) {
		case M500F: symbollen = 256; _xpsk = true; numcarriers = 4; idepth = 2000; flushlength = 200; dcdbits = 192; vestigial = true; break;
		case M750F: symbollen = 128; _8psk = true; numcarriers = 3; idepth = 3600; flushlength = 360; dcdbits = 384; vestigial = true; break;
		case M2000F: symbollen = 128; _8psk = true; _puncturing = true; numcarriers = 8; idepth = 4800; flushlength = 480; dcdbits = 1536; vestigial = true; break;
		case M2000: symbollen = 64; _8psk = true; _disablefec = true; numcarriers = 4; dcdbits = 1536; vestigial = true; break;
		case M3500: symbollen = 64; _8psk = true; _disablefec = true; numcarriers = 7; dcdbits = 1536; vestigial = false; break;
		}
		if (_qpsk || _xpsk) symbits = 2; else if (_8psk) symbits = 3; else if (_16psk) symbits = 4; else symbits = 1;
		if (mode == M500F) enc = new encoder(THOR_K15, K15_POLY1, K15_POLY2);
		else if (mode == M2000F) enc = new encoder(K11, K11_POLY1, K11_POLY2);
		else if (!_disablefec) enc = new encoder(K13, K13_POLY1, K13_POLY2);
		Txinlv = new interleave(2, idepth, INTERLEAVE_FWD);
		tx_shape = new double[symbollen];
		for (int i = 0; i < symbollen; i++) tx_shape[i] = 0.5 * cos(i * M_PI / symbollen) + 0.5;
		sc_bw = samplerate / symbollen; inter_carrier = separation * sc_bw;
		for (int car = 0; car < numcarriers; car++) { phaseacc[car] = 0; prevsymbol[car] = cmplx(1.0, 0.0); }
		bitshreg = 0; vphase = 0; maxamp = 0;
		if (mode == M500F || mode == M750F || mode == M2000F) { enc->init(); Txinlv->flush(); }
	}

	void transmit(double *buf, int len) { for (int i = 0; i < len; i++) audio.push_back(buf[i]); }

	void tx_carriers() {
		double delta[MAX_CARRIERS]; double ival, qval, shapeA, shapeB; cmplx symbol; double frequencies[MAX_CARRIERS];
		frequencies[0] = txfreq + ((-1 * numcarriers) + 1) * inter_carrier / 2;
		delta[0] = TWOPI * frequencies[0] / samplerate;
		for (int car = 1; car < symbols; car++) { frequencies[car] = frequencies[car - 1] + inter_carrier; delta[car] = TWOPI * frequencies[car] / samplerate; }
		int sym;
		for (int car = 0; car < symbols; car++) {
			sym = txsymbols[car];
			if (_xpsk && !_disablefec) symbol = prevsymbol[car] * graymapped_xpsk_pos[(sym & 3)];
			else if (_8psk && !_disablefec) symbol = prevsymbol[car] * graymapped_8psk_pos[(sym & 7)];
			else {
				if (_xpsk) sym = sym * 4 + 2; else if (_8psk) sym *= 2; else { if (_qpsk && !reverse) sym = (4 - sym) & 3; sym *= 4; }
				symbol = prevsymbol[car] * sym_vec_pos[(sym & SVP_MASK)];
			}
			for (int i = 0; i < symbollen; i++) {
				shapeA = tx_shape[i]; shapeB = (1.0 - shapeA);
				ival = shapeA * prevsymbol[car].real() + shapeB * symbol.real();
				qval = shapeA * prevsymbol[car].imag() + shapeB * symbol.imag();
				if (car != 0) outbuf[i] += (ival * cos(phaseacc[car]) + qval * sin(phaseacc[car])) / numcarriers;
				else outbuf[i] = (ival * cos(phaseacc[car]) + qval * sin(phaseacc[car])) / numcarriers;
				phaseacc[car] += delta[car]; if (phaseacc[car] > TWOPI) phaseacc[car] -= TWOPI;
			}
			prevsymbol[car] = symbol;
		}
		double amp = 0; bool tx_vestigial = false;
		if (vestigial && pilot) { tx_vestigial = true; amp = pow(10, pilot_db / 20.0) * maxamp; }
		if (tx_vestigial) {
			double dvp = TWOPI * (frequencies[0] - sc_bw) / samplerate;
			for (int i = 0; i < symbollen; i++) { outbuf[i] += amp * cos(vphase); outbuf[i] /= (1 + amp); vphase += dvp; if (vphase > TWOPI) vphase -= TWOPI; }
		}
		maxamp = 0;
		for (int i = 0; i < symbollen; i++) if (maxamp < fabs(outbuf[i])) maxamp = fabs(outbuf[i]);
		if (maxamp) for (int i = 0; i < symbollen; i++) outbuf[i] /= maxamp;
		transmit(outbuf, symbollen);
	}

	void tx_symbol(int sym) { txsymbols[symbols] = sym; if (++symbols < numcarriers) return; tx_carriers(); symbols = 0; }

	int bitcount_p = 0, bitcount_x = 0; unsigned int xpsk_sym_p = 0, xpsk_sym_x = 0;

	void tx_xpsk(int bit) {
		int &bitcount = bitcount_x; unsigned int &xpsk_sym = xpsk_sym_x; int fecbits = 0;
		if ((_8psk && _puncturing) || _xpsk || _16psk) if ((bitcount & 0x1)) bitcount = 0;
		bitshreg = enc->encode(bit);
		Txinlv->bits(&bitshreg);
		fecbits = bitshreg;
		if (_xpsk) { xpsk_sym = (unsigned int)fecbits; tx_symbol(xpsk_sym); return; }
		else if (_8psk && _puncturing) {
			if (0 == bitcount) { xpsk_sym = (unsigned int)fecbits; bitcount = 2; return; }
			else if (2 == bitcount) { xpsk_sym |= ((unsigned int)fecbits & 1) << 2; tx_symbol(xpsk_sym & 7); xpsk_sym = bitcount = 0; return; }
		}
		else if (_8psk) {
			if (0 == bitcount) { xpsk_sym = (unsigned int)fecbits; bitcount = 2; return; }
			else if (1 == bitcount) { xpsk_sym |= ((unsigned int)fecbits & 1) << 1; xpsk_sym |= ((unsigned int)fecbits & 2) << 1; tx_symbol(xpsk_sym); xpsk_sym = bitcount = 0; return; }
			else if (2 == bitcount) { xpsk_sym |= ((unsigned int)fecbits & 1) << 2; tx_symbol(xpsk_sym); xpsk_sym = bitcount = 0; xpsk_sym |= ((unsigned int)fecbits & 2) >> 1; bitcount = 1; return; }
		}
	}

	void tx_bit(int bit) {
		unsigned int sym;
		if (_16psk || _8psk || _xpsk) {
			if (_disablefec) { xpsk_sym_p |= bit << bitcount_p++; if (bitcount_p == symbits) { tx_symbol(xpsk_sym_p); xpsk_sym_p = bitcount_p = 0; } }
			else tx_xpsk(bit);
		} else { sym = bit << 1; tx_symbol(sym); }
	}

	void tx_char(unsigned char c) {
		const char *code = varienc(c);
		while (*code) { tx_bit((*code - '0')); code++; }
	}

	void tx_flush() {
		if (!_disablefec) { for (int i = 0; i < flushlength; i++) tx_char(0); }
		else {
			for (int i = 0; i < symbits; i++) tx_char(0);
			int symbol = _8psk ? 4 : 2;
			for (int i = 0; i <= 96; i++) tx_symbol(symbol);
		}
		for (int i = 0; i < 2048; i++) outbuf[i] = 0;
		transmit(outbuf, 2048);
	}

	void clearbits() { bitshreg = 0; enc->init(); Txinlv->flush(); }

	void run(const std::string &text) {
		// preamble (tx_process)
		if (mode == M500F || mode == M750F || mode == M2000F) {
			clearbits();
			for (int i = 0; i < 5; i++) tx_char(0);
			tx_char(10);
		} else if (_8psk) {
			if (_disablefec) { for (int i = 0; i < dcdbits; i++) tx_symbol(0); tx_char(0); }
		}
		for (char c : text) tx_char((unsigned char)c);
		tx_flush();
	}
};

int main(int argc, char **argv) {
	if (argc < 5) return 1;
	int mode = atoi(argv[1]); double f = atof(argv[2]); std::string text = argv[3]; const char *out = argv[4];
	Psk p(mode, f);
	if (argc > 5 && strcmp(argv[5], "none") != 0) { p.pilot = true; p.pilot_db = atof(argv[5]); }
	p.run(text);
	FILE *fp = fopen(out, "wb"); int n = (int)p.audio.size(); int r = 16000, v; short s = 1;
	fwrite("RIFF", 1, 4, fp); v = 36 + n * 2; fwrite(&v, 4, 1, fp); fwrite("WAVEfmt ", 1, 8, fp); v = 16; fwrite(&v, 4, 1, fp); fwrite(&s, 2, 1, fp); fwrite(&s, 2, 1, fp); fwrite(&r, 4, 1, fp); v = 32000; fwrite(&v, 4, 1, fp); s = 2; fwrite(&s, 2, 1, fp); s = 16; fwrite(&s, 2, 1, fp); fwrite("data", 1, 4, fp); v = n * 2; fwrite(&v, 4, 1, fp);
	for (double d : p.audio) { short x = (short)lrint(d * 12000.0); fwrite(&x, 2, 1, fp); }
	fclose(fp); return 0;
}
// parity() from fldigi misc.cxx
int parity(unsigned long w) { w ^= w >> 16; w ^= w >> 8; w ^= w >> 4; w ^= w >> 2; w ^= w >> 1; return w & 1; }
