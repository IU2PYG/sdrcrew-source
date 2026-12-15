using System;

namespace SDRCrew.Web.Services.Dab
{
    // Reed-Solomon(120,110) decoder over GF(2^8) for DAB+ superframes (clause 5.3.1, ETSI TS 102
    // 563) - each of the (bitRate/8) interleaved RS codewords per superframe can have up to 5 byte
    // errors corrected. Ported directly from dab-cmdline's reed-solomon.cpp (itself Phil Karn's
    // classic decoder: syndrome computation -> Berlekamp-Massey -> Chien search -> Forney), the
    // same reference every other piece of this decoder was cross-validated against. Encoding is
    // not needed (this project only ever receives/decodes), so only the decode path is ported.
    public class DabReedSolomon
    {
        private readonly DabGalois _gf;
        private readonly int _codeLength;
        private readonly int _fcr;
        private readonly int _prim;
        private readonly int _nroots;
        private readonly int _iprim;

        public DabReedSolomon(int symsize, int gfpoly, int fcr, int prim, int nroots)
        {
            _gf = new DabGalois(symsize, gfpoly);
            _codeLength = _gf.CodeLength;
            _fcr = fcr;
            _prim = prim;
            _nroots = nroots;

            int iprim;
            for (iprim = 1; (iprim % prim) != 0; iprim += _codeLength) { }
            _iprim = iprim / prim;
        }

        // r: cutlen+ (codeLength-cutlen) bytes of received data (the real, transmitted symbols -
        // the first `cutlen` symbols of the notional full-length codeword are virtually zero, a
        // shortened-code trick, not actually transmitted). d: corrected (codeLength-cutlen-nroots)
        // info bytes out. Returns the number of corrected errors, or a negative value on failure
        // (uncorrectable - caller should treat the whole superframe as bad, same as dab-cmdline's
        // own `if (ler < 0) return false`).
        public int Decode(byte[] r, byte[] d, int cutlen)
        {
            var rf = new byte[_codeLength];
            for (var i = cutlen; i < _codeLength; i++) rf[i] = r[i - cutlen];

            var ret = DecodeRs(rf);
            for (var i = cutlen; i < _codeLength - _nroots; i++) d[i - cutlen] = rf[i];
            return ret;
        }

        private int DecodeRs(byte[] data)
        {
            var syndromes = new byte[_nroots];
            var lambda = new byte[_nroots + 1];
            var rootTable = new byte[_nroots];
            var locTable = new byte[_nroots];
            var omega = new byte[_nroots + 1];

            if (ComputeSyndromes(data, syndromes)) return 0; // no errors

            var lambdaDegree = ComputeLambda(syndromes, lambda);
            var rootCount = ComputeErrors(lambda, lambdaDegree, rootTable, locTable);
            if (rootCount < 0) return -1;

            var omegaDegree = ComputeOmega(syndromes, lambda, lambdaDegree, omega);

            for (var j = rootCount - 1; j >= 0; j--)
            {
                ushort num1 = 0;
                for (var i = omegaDegree; i >= 0; i--)
                {
                    if (omega[i] != _codeLength)
                    {
                        var tmp = _gf.MultiplyPower(omega[i], _gf.PowPower((ushort)i, rootTable[j]));
                        num1 = _gf.AddPoly(num1, _gf.Power2Poly(tmp));
                    }
                }
                var tmp2 = _gf.MultiplyPower(_gf.PowPower(rootTable[j], (ushort)_gf.DividePower((ushort)_fcr, 1)), (ushort)_codeLength);
                ushort num2 = _gf.Power2Poly(tmp2);

                ushort den = 0;
                var upper = Math.Min(lambdaDegree, _nroots - 1) & ~1;
                for (var i = upper; i >= 0; i -= 2)
                {
                    if (lambda[i + 1] != _codeLength)
                    {
                        var tmp = _gf.MultiplyPower(lambda[i + 1], _gf.PowPower((ushort)i, rootTable[j]));
                        den = _gf.AddPoly(den, _gf.Power2Poly(tmp));
                    }
                }
                if (den == 0) return -1;

                if (num1 != 0)
                {
                    if (locTable[j] >= (byte)(_codeLength - _nroots))
                        rootCount--;
                    else
                    {
                        var tmp1 = (ushort)(_codeLength - _gf.Poly2Power(den));
                        var tmp2b = _gf.MultiplyPower(_gf.Poly2Power(num1), _gf.Poly2Power(num2));
                        tmp2b = _gf.MultiplyPower(tmp2b, tmp1);
                        var corr = _gf.Power2Poly(tmp2b);
                        data[locTable[j]] = (byte)_gf.AddPoly(data[locTable[j]], corr);
                    }
                }
            }
            return rootCount;
        }

        private byte GetSyndrome(byte[] data, int root)
        {
            ushort syn = data[0];
            for (var j = 1; j < _codeLength; j++)
            {
                if (syn == 0)
                    syn = data[j];
                else
                {
                    var uu1 = _gf.PowPower(_gf.MultiplyPower((ushort)_fcr, (ushort)root), (ushort)_prim);
                    syn = _gf.AddPoly(data[j], _gf.Power2Poly(_gf.MultiplyPower(_gf.Poly2Power(syn), uu1)));
                }
            }
            return (byte)syn;
        }

        private bool ComputeSyndromes(byte[] data, byte[] syndromes)
        {
            ushort synError = 0;
            for (var i = 0; i < _nroots; i++)
            {
                syndromes[i] = GetSyndrome(data, i);
                synError |= syndromes[i];
            }
            return synError == 0;
        }

        private int ComputeLambda(byte[] syndromes, byte[] lambda)
        {
            uint k = 1, l = 0;
            var corrector = new byte[_nroots];
            Array.Clear(lambda, 0, _nroots);

            byte error = syndromes[0];
            lambda[0] = 1;
            corrector[1] = 1;

            while (k < _nroots)
            {
                var oldLambda = (byte[])lambda.Clone();
                for (var i = 0; i < _nroots; i++)
                    lambda[i] = (byte)_gf.AddPoly(lambda[i], _gf.MultiplyPoly(error, corrector[i]));

                if (2 * l < k && error != 0)
                {
                    l = k - l;
                    for (var i = 0; i < _nroots; i++)
                        corrector[i] = (byte)_gf.DividePoly(oldLambda[i], error);
                }

                for (var i = _nroots - 1; i >= 1; i--) corrector[i] = corrector[i - 1];
                corrector[0] = 0;

                error = syndromes[k];
                for (var i = 1; i <= k; i++)
                    error = (byte)_gf.AddPoly(error, _gf.MultiplyPoly(syndromes[k - i], lambda[i]));
                k += 1;
            }

            var degLambda = 0;
            for (var i = 0; i < _nroots; i++)
            {
                if (lambda[i] != 0) degLambda = i;
                lambda[i] = (byte)_gf.Poly2Power(lambda[i]);
            }
            return degLambda;
        }

        private int ComputeErrors(byte[] lambda, int degLambda, byte[] rootTable, byte[] locTable)
        {
            var rootCount = 0;
            var workRegister = (byte[])lambda.Clone(); // lambda is already sized nroots+1

            for (int i = 1, k = _iprim - 1; i <= _codeLength; i++, k += _iprim)
            {
                ushort result = 1;
                for (var j = degLambda; j > 0; j--)
                {
                    if (workRegister[j] != _codeLength)
                    {
                        workRegister[j] = (byte)_gf.MultiplyPower(workRegister[j], (ushort)j);
                        result = _gf.AddPoly(result, _gf.Power2Poly(workRegister[j]));
                    }
                }
                if (result != 0) continue;
                if (rootCount >= rootTable.Length) return -1;
                rootTable[rootCount] = (byte)i;
                locTable[rootCount] = unchecked((byte)k); // matches dab-cmdline's own implicit int16_t->uint8_t store
                rootCount++;
            }
            if (rootCount != degLambda) return -1;
            return rootCount;
        }

        private int ComputeOmega(byte[] syndromes, byte[] lambda, int degLambda, byte[] omega)
        {
            var degOmega = 0;
            for (var i = 0; i < _nroots; i++)
            {
                ushort tmp = 0;
                var jMax = Math.Min(degLambda, i);
                for (var j = jMax; j >= 0; j--)
                {
                    if (_gf.Poly2Power(syndromes[i - j]) != _codeLength && lambda[j] != _codeLength)
                    {
                        var res = _gf.Power2Poly(_gf.MultiplyPower(_gf.Poly2Power(syndromes[i - j]), lambda[j]));
                        tmp = _gf.AddPoly(tmp, res);
                    }
                }
                if (tmp != 0) degOmega = i;
                omega[i] = (byte)_gf.Poly2Power(tmp);
            }
            omega[_nroots] = (byte)_codeLength;
            return degOmega;
        }
    }
}
