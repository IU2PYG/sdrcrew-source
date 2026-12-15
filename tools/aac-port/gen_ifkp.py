import re
src = open('C:/Users/Juri/AppData/Local/Temp/fl/ifkp/ifkp_varicode.cxx', encoding='utf-8', errors='replace').read()

m = re.search(r'int ifkp_varicode\[\]\[2\] = \{(.*?)\};', src, flags=re.S)
body = re.sub(r'//[^\n]*', '', m.group(1))
pairs = re.findall(r'\{\s*(-?\d+)\s*,\s*(-?\d+)\s*\}', body)
assert len(pairs) == 256, len(pairs)
m2 = re.search(r'int ifkp_varidecode\[\] = \{(.*?)\};', src, flags=re.S)
body2 = re.sub(r'//[^\n]*', '', m2.group(1))
dec = [int(x) for x in re.findall(r'-?\d+', body2)]
out = ['// Generated from fldigi (GPL-3, W1HKJ) ifkp_varicode.cxx by tools/aac-port/gen_ifkp.py - do not edit by hand.\n',
       'namespace SDRCrew.Web.Services.Modes\n{\n    internal static class IfkpVaricode\n    {\n',
       '        /// <summary>For each character, its first and second nibble (the second only counts when it is above 28).</summary>\n',
       '        public static readonly byte[][] Codes =\n        {\n']
for a, b in pairs:
    out.append(f'            new byte[] {{ {a}, {b} }},\n')
out.append('        };\n\n        /// <summary>Decode table: [prev] for two single nibbles, [prev * 32 + curr] when the second nibble is 29, 30 or 31; -1 = none.</summary>\n        public static readonly short[] Decode =\n        {\n')
for i in range(0, len(dec), 32):
    out.append('            ' + ', '.join(str(v) for v in dec[i:i + 32]) + ',\n')
out.append('        };\n    }\n}\n')
open('F:/Source/SdrHub/src/SDRCrew.Web/Services/Modes/IfkpVaricode.cs', 'w', encoding='utf-8').write(''.join(out))
print(len(dec), 'decode entries')
