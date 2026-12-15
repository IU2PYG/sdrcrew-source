"""Builds CcsdsLinks.g.cs from the pipeline descriptions of SatDump (GPL-3, resources/pipelines).
Usage: python -I make.py <SatDump folder> <output .cs>
Only the chains SDRCrew has a generic receiver for: psk_demod / pm_demod followed by one of the CCSDS decoders (convolutional, simple, LDPC, turbo)."""
import json, os, re, sys

def strip(s):
    s = re.sub(r'(?m)(^|[\s,{\[])//.*$', r'\1', s)
    s = re.sub(r'/\*.*?\*/', '', s, flags=re.S)
    return re.sub(r',(\s*[}\]])', r'\1', s)

def cs(s): return '"' + str(s).replace('\\', '\\\\').replace('"', '\\"') + '"'
def num(x): return repr(float(x)) if float(x) != int(float(x)) else str(int(float(x)))
def b(x): return 'true' if x else 'false'

def main(root, out):
    d = os.path.join(root, 'resources', 'pipelines')
    rows = []
    # three SatDump modules of their own that are plain chains in disguise: (soft, cadu) parameters that express them
    special = {
        # terra_db_demod is a BPSK demodulator at twice the listed symbol rate
        'terra_db': (dict(constellation='bpsk', symbolrate=26250000.0, rrc_alpha=0.5, pll_bw=0.004), None),
        # aqua_db_decoder: offset QPSK, NRZ-M on each of the two rails
        'aqua_db': (None, dict(constellation='oqpsk', cadu_size=8192, rs_i=4, nrzm_rails=True)),
        # metop_dump_decoder: hard QPSK frames of 1024 bytes
        'metop_dump': (None, dict(constellation='qpsk', cadu_size=8192, rs_i=4)),
    }
    for f in sorted(os.listdir(d)):
        if not f.endswith('.json'): continue
        for pid, p in json.loads(strip(open(os.path.join(d, f), encoding='utf-8').read())).items():
            w = p.get('work', {})
            soft = w.get('soft', {})
            dem = soft.get('module')
            dvb = [x for x in w.values() if isinstance(x, dict) and x.get('module') == 'dvbs_demod']
            if dvb:      # DVB-S: our own decoder writes a transport stream
                sp = dvb[0].get('parameters', {}); freqs = p.get('frequencies') or []
                rows.append(f'        new({cs(pid)}, {cs(p.get("name", pid))}, {num(freqs[0][1] / 1e6 if freqs else 0)}, false, "qpsk", {num(sp["symbolrate"])}, 0.35, 0, {num(sp.get("pll_bw", 0.003))}) '
                            f'{{ Constellation = "qpsk", CaduBits = 1504, Derandomize = false, Coding = "dvbs", Extension = "ts" }},')
                continue
            s2 = [x for x in w.values() if isinstance(x, dict) and x.get('module') == 'dvbs2_demod']
            if s2 and pid != 'fengyun4_a_hrit23':      # (that one is the FY-4 HRIT receiver we already have)
                sp = s2[0].get('parameters', {}); freqs = p.get('frequencies') or []
                cadu = any(isinstance(x, dict) and x.get('module') in ('gk2a_uhrit_cadu_extractor', 'goes_grb_cadu_extractor') for x in w.values())
                rows.append(f'        new({cs(pid)}, {cs(p.get("name", pid))}, {num(freqs[0][1] / 1e6 if freqs else 0)}, false, "qpsk", {num(sp.get("symbolrate", 1000000))}, {num(sp.get("rrc_alpha", 0.25))}, 0, 0.005) '
                            f'{{ Constellation = "qpsk", CaduBits = {16384 if cadu else 1504}, Derandomize = false, Coding = "{"s2cadu" if cadu else "s2"}", Extension = "{"cadu" if cadu else "ts"}" }},')
                continue
            if pid == 'cfosat1_dump' and 'psk_demod' in soft:      # (the pipeline is written differently from the others)
                soft = {'module': 'psk_demod', 'parameters': soft['psk_demod']}; dem = 'psk_demod'
            sdem, sdec = special.get(pid, (None, None))
            modules = {v.get('module') for v in w.values() if isinstance(v, dict) and v.get('module')}
            if modules & {'geoscan_decoder', 'lucky7_demod'}:      # small satellites: our amateur packet bank
                freqs = p.get('frequencies') or []; rate = 4800 if 'lucky7_demod' in modules else 9600
                rows.append(f'        new({cs(pid)}, {cs(p.get("name", pid))}, {num(freqs[0][1] / 1e6 if freqs else 0)}, false, "fsk", {rate}, 0.5, 0, 0.01) '
                            f'{{ Constellation = "bpsk", CaduBits = 1024, Derandomize = false, Coding = "ham", Extension = "txt" }},')
                continue
            fsk = dem in ('fsk_demod', 'xfsk_burst_demod', 'orbcomm_stx_demod')
            if dem not in ('psk_demod', 'pm_demod', 'terra_db_demod') and not fsk: continue
            dec = None
            if fsk:
                soft = {'parameters': dict(soft['parameters'], constellation='fsk')}; dem = 'psk_demod'
            ax25 = w.get('frm', {}).get('module') == 'ax25_decoder' and w['frm']['parameters'].get('g3ruh') and w['frm']['parameters'].get('nrzi')
            if ax25:
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'bpsk', 'cadu_size': 8192, 'rs_i': 0, 'ax25': True}}
            # SatDump only demodulates these: we save the soft symbols as it does
            elif modules and modules <= {'psk_demod', 'pm_demod', 'soft2hard'} and soft.get('parameters', {}).get('constellation', 'bpsk') != '8psk':
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': soft['parameters'].get('constellation', 'bpsk'), 'cadu_size': 8192, 'rs_i': 0, 'dump': True}}
            if sdem: soft = {'parameters': sdem}; dem = 'psk_demod'
            if sdec: dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': sdec}
            for lvl in ('cadu', 'frm', 'frames'):
                if w.get(lvl, {}).get('module') in ('ccsds_conv_concat_decoder', 'ccsds_simple_psk_decoder', 'ccsds_ldpc_decoder', 'ccsds_turbo_decoder'):
                    dec = w[lvl]
            fy = [w[l] for l in ('cadu', 'frm', 'frames') if w.get(l, {}).get('module') in ('fengyun_ahrpt_decoder', 'fengyun_mpt_decoder')]
            if fy and dem == 'psk_demod':
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'qpsk', 'cadu_size': 8192, 'rs_i': 4, 'rs_usecheck': False,
                       'fy': 'fy3mpt' if fy[0]['module'] == 'fengyun_mpt_decoder' else 'fy3', 'invert': fy[0].get('parameters', {}).get('invert_second_viterbi', True)}}
            if w.get('svissr', {}).get('module') == 'fengyun_svissr_decoder':
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'bpsk', 'cadu_size': 354848, 'rs_i': 0, 'svissr': True}}
            if w.get('gvar', {}).get('module') == 'goes_gvar_decoder':
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'bpsk', 'cadu_size': 262288, 'rs_i': 0, 'gvar': True}}
            spx = [w[l] for l in ('cadu', 'frm', 'frames') if w.get(l, {}).get('module') == 'spacex_tlm_decoder']
            if spx:      # Falcon 9 / Starship: CCSDS marker, RS(255,239) five deep, randomizer under the code
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'oqpsk' if spx[0]['parameters'].get('qpsk') else 'bpsk', 'cadu_size': 10232,
                       'rs_i': 5, 'rs_type': 'rs239', 'derand_after_rs': True, 'rs_usecheck': True}}
            meteor = [x for x in w.values() if isinstance(x, dict) and x.get('module') in ('meteor_xband_decoder', 'meteor_qpsk_kmss_decoder')]
            if meteor:
                narrow = any(isinstance(x, dict) and x.get('parameters', {}).get('instrument_type') == 'mtvza' for x in w.values())
                kind = 'meteor_kmss_q' if meteor[0]['module'] == 'meteor_qpsk_kmss_decoder' else 'meteor_mtvza' if narrow else 'meteor_kmss'
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'qpsk' if kind == 'meteor_kmss_q' else 'bpsk', 'cadu_size': 3040 if narrow else 481280, 'rs_i': 0, 'raw': kind, 'ext': 'mtvza' if narrow else 'kmss'}}
            if 'kanopusv_decoder' in modules:
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'qpsk', 'cadu_size': 24448, 'rs_i': 0, 'raw': 'kanopus', 'ext': 'pmss'}}
            if 'orbcomm_stx_demod' in modules:
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'fsk', 'cadu_size': 4800, 'rs_i': 0, 'raw': 'stx', 'ext': 'frm'}}
            if 'spino_decoder' in modules:
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'bpsk', 'cadu_size': 2400, 'rs_i': 0, 'raw': 'spino', 'ext': 'frm'}}
            if 'oceansat2_db_decoder' in modules:
                dec = {'module': 'ccsds_simple_psk_decoder', 'parameters': {'constellation': 'qpsk', 'cadu_size': 737760, 'rs_i': 0, 'raw': 'oceansat', 'ext': 'ocm'}}
            # formats that are not CCSDS: our own framers (RawLinks.cs)
            raw = None
            for x in w.values():
                m = x.get('module') if isinstance(x, dict) else None
                if m in ('noaa_gac_decoder', 'noaa_dsb_decoder', 'goesn_sd_decoder', 'goes_mdl_decoder', 'insat_imager_decoder'):
                    raw = {'noaa_gac_decoder': ('gac', 'frm', 33270), 'noaa_dsb_decoder': ('dsb', 'tip', 832), 'goesn_sd_decoder': ('sd', 'sd', 480),
                           'goes_mdl_decoder': ('mdl', 'mdl', 3712), 'insat_imager_decoder': ('insat', 'frm', 4320000)}[m]
            if raw:
                dec = {'module': 'ccsds_conv_concat_decoder' if raw[0] == 'insat' else 'ccsds_simple_psk_decoder',
                       'parameters': {'constellation': 'bpsk', 'cadu_size': raw[2], 'rs_i': 0, 'raw': raw[0], 'ext': raw[1]}}
                if raw[0] == 'insat': dec['parameters'].update({'nrzm': True, 'asm': '0x0eb8cec1'})
                if raw[0] == 'dsb': soft = {'parameters': dict(soft['parameters'], symbolrate=16640)}      # split phase: two chips a bit
            if not dec: continue
            sp, dp = soft.get('parameters', {}), dec.get('parameters', {})
            conv = dec['module'] == 'ccsds_conv_concat_decoder'
            cons = dp.get('constellation', 'bpsk')
            coding = {'ccsds_ldpc_decoder': 'ldpc', 'ccsds_turbo_decoder': 'turbo'}.get(dec['module'], '')
            extra = []
            if coding:
                rate = dp['ldpc_rate'] if coding == 'ldpc' else dp['turbo_rate']
                block = int(dp.get('ldpc_block_size', 0) if coding == 'ldpc' else dp['turbo_base'])
                internal = int(dp.get('internal_cadu_size', 0)) if dp.get('internal_stream') else 0
                if internal: size = internal
                elif coding == 'turbo': size = (block + 4) * 8
                elif rate == '7/8': size = 32 + 8160
                else: size = 64 + block * {'1/2': 4, '2/3': 3, '4/5': 5}[rate] // (2 if rate != '4/5' else 4)
                dp = dict(dp, cadu_size=size)
                extra = [('Coding', cs(coding)), ('CodeRate', cs(rate)), ('CodeBlock', str(block)),
                         ('Iterations', str(int(dp.get('ldpc_iterations', dp.get('turbo_iters', 10))))),
                         ('InternalBits', str(internal)), ('InternalAsm', '0x%08X' % int(str(dp.get('internal_asm', '0x1acffc1d')), 16))]
            freqs = p.get('frequencies') or []
            freq = freqs[0][1] / 1e6 if freqs else 0
            fields = [
                cs(pid), cs(p.get('name', pid)), num(freq), b(dem == 'pm_demod'),
                cs(sp.get('constellation', 'bpsk') if dem == 'psk_demod' else 'bpsk'),
                num(sp['symbolrate']), num(sp.get('rrc_alpha', 0.5) / (100 if sp.get('rrc_alpha', 0.5) > 1 else 1)), num(sp.get('subcarrier_offset', 0)), num(sp.get('pll_bw', 0.01)),
            ]
            named = [
                ('Convolutional', b(conv)), ('Constellation', cs(cons)), ('Rate', cs(dp.get('conv_rate', '1/2'))),
                ('CaduBits', str(int(dp['cadu_size']))), ('Asm', '0x%08X' % int(str(dp.get('asm', '0x1acffc1d')), 16)),
                ('NrzM', b(dp.get('nrzm', False))), ('Derandomize', b(dp.get('derandomize', True))),
                ('DerandAfterRs', b(dp.get('derand_after_rs', False))), ('DerandStart', str(int(dp.get('derand_start', 4)))),
                ('RsDepth', str(int(dp.get('rs_i', 0)))), ('Rs239', b(dp.get('rs_type') == 'rs239')),
                ('DualBasis', b(dp.get('rs_dualbasis', True))), ('Fill', str(max(0, int(dp.get('rs_fill_bytes', 0))))),
                ('RsCheck', b(dp.get('rs_usecheck', False))), ('IqInvert', b(dp.get('iq_invert', False))),
                ('SwapIq', b(dp.get('qpsk_swap_iq', False))), ('DiffSwap', b(dp.get('qpsk_swap_diff', True))),
                ('Extension', cs('cadu' if dp.get('ccsds', True) else 'frm')), ('NrzmRails', b(dp.get('nrzm_rails', False))),
            ]
            if 'fy' in dp: extra = [('Coding', cs(dp['fy']))]
            if 'svissr' in dp: extra = [('Coding', cs('svissr')), ('Derandomize', 'false'), ('Extension', cs('svissr'))]
            if 'ax25' in dp: extra = [('Coding', cs('ax25')), ('Derandomize', 'false'), ('Extension', cs('kss'))]
            if 'dump' in dp: extra = [('Coding', cs('dump')), ('Derandomize', 'false'), ('Extension', cs('soft'))]
            named += extra
            if 'gvar' in dp: named += [('Coding', cs('gvar')), ('Derandomize', 'false'), ('Extension', cs('gvar'))]
            if 'raw' in dp: named += [('Coding', cs(dp['raw'])), ('Derandomize', 'false'), ('Extension', cs(dp['ext']))]
            named = list(dict(named).items())
            rows.append('        new(' + ', '.join(fields) + ') { ' + ', '.join(f'{k} = {v}' for k, v in named) + ' },')
    with open(out, 'w', encoding='utf-8', newline='\r\n') as o:
        o.write('// <auto-generated>\n// Made by tools/SatDumpTable/make.py from the pipeline descriptions of SatDump (https://github.com/SatDump/SatDump, GPL-3.0). Do not edit by hand.\n// </auto-generated>\n')
        o.write('namespace SDRCrew.Web.Services.Satellite\n{\n    public static partial class CcsdsLinks\n    {\n        public static readonly CcsdsLink[] All =\n        {\n')
        o.write('\n'.join(rows) + '\n        };\n    }\n}\n')
    print(len(rows), 'links')

main(sys.argv[1], sys.argv[2])
