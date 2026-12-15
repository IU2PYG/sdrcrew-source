namespace SDRCrew.Web.Services.Dab
{
    // GF(2^8) log/antilog arithmetic for Reed-Solomon (clause 5.3.1 uses RS(120,110) over this
    // field). Ported directly from dab-cmdline's galois.cpp (Phil Karn's classic RS toolkit),
    // method-for-method, since a subtly wrong field table would corrupt every RS operation in a
    // way no amount of downstream debugging could distinguish from a "just bad channel" outcome.
    public class DabGalois
    {
        private readonly int _mm;
        private readonly int _codeLength;
        private readonly int _dQ;
        private readonly ushort[] _alphaTo;
        private readonly ushort[] _indexOf;

        public int CodeLength => _codeLength;

        public DabGalois(int symsize, int gfpoly)
        {
            _mm = symsize;
            _codeLength = (1 << symsize) - 1;
            _dQ = 1 << symsize;
            _alphaTo = new ushort[_codeLength + 1];
            _indexOf = new ushort[_codeLength + 1];

            _indexOf[0] = (ushort)_codeLength;
            _alphaTo[_codeLength] = 0;

            var sr = 1;
            for (var i = 0; i < _codeLength; i++)
            {
                _indexOf[sr] = (ushort)i;
                _alphaTo[i] = (ushort)sr;
                sr <<= 1;
                if ((sr & (1 << symsize)) != 0) sr ^= gfpoly;
                sr &= _codeLength;
            }
        }

        private int Modnn(int x)
        {
            while (x >= _codeLength)
            {
                x -= _codeLength;
                x = (x >> _mm) + (x & _codeLength);
            }
            return x;
        }

        public ushort AddPoly(ushort a, ushort b) => (ushort)(a ^ b);
        public ushort Poly2Power(ushort a) => _indexOf[a];
        public ushort Power2Poly(ushort a) => _alphaTo[a];
        public ushort MultiplyPower(ushort a, ushort b) => (ushort)Modnn(a + b);

        public ushort MultiplyPoly(ushort a, ushort b)
        {
            if (a == 0 || b == 0) return 0;
            return _alphaTo[MultiplyPower(_indexOf[a], _indexOf[b])];
        }

        public ushort DividePower(ushort a, ushort b) => (ushort)Modnn(_dQ - 1 + a - b);

        public ushort DividePoly(ushort a, ushort b)
        {
            if (a == 0) return 0;
            return _alphaTo[DividePower(_indexOf[a], _indexOf[b])];
        }

        public ushort PowPower(ushort a, ushort n) => a == 0 ? (ushort)0 : (ushort)((a * n) % (_dQ - 1));
    }
}
