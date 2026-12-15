import os, sys, glob, struct, subprocess, shutil
runs = r'C:\fl\aacdrm\dreamrun\runs'
out = r'C:\fl\aacdrm\dump\logs'
os.makedirs(out, exist_ok=True)
ref = r'C:\fl\aacdrm\ref.exe'


def parse(b):
    p = 0
    segs = []
    while p + 2 <= len(b):
        ln = b[p] | b[p + 1] << 8
        if ln == 0xFFFF:
            if p + 8 > len(b): break
            segs.append([b[p + 3], b[p + 4] | b[p + 5] << 8 | b[p + 6] << 16, []])
            p += 8
            continue
        if p + 3 + ln > len(b) or not segs: break
        segs[-1][2].append((b[p + 2], bytes(b[p + 3:p + 3 + ln])))
        p += 3 + ln
    return segs


def write_log(path, segs):
    with open(path, 'wb') as f:
        for mode, rate, frames in segs:
            f.write(bytes([0xFF, 0xFF, 0, mode, rate & 255, rate >> 8 & 255, rate >> 16 & 255, 0]))
            for crc, data in frames:
                f.write(struct.pack('<H', len(data)) + bytes([crc]) + data)


def run_refs(name, segs):
    for i, (mode, rate, frames) in enumerate(segs):
        if not frames: continue
        sp = os.path.join(out, '%s.log.%d.bin' % (name, i))
        with open(sp, 'wb') as f:
            for crc, data in frames:
                f.write(struct.pack('<H', len(data)) + bytes([crc]) + data)
        rp = os.path.join(out, '%s.log.%d.ref' % (name, i))
        r = subprocess.run([ref, sp, rp, str(mode), str(rate)], capture_output=True, text=True)
        print(name, 'seg', i, 'mode', mode, 'rate', rate, 'frames', len(frames), r.stderr.strip())


for d in sorted(glob.glob(os.path.join(runs, '*'))):
    fb = os.path.join(d, 'frames.bin')
    if not os.path.exists(fb) or os.path.getsize(fb) < 100:
        continue
    name = os.path.basename(d)
    segs = parse(open(fb, 'rb').read())
    write_log(os.path.join(out, name + '.log'), segs)
    run_refs(name, segs)
    if any(m >= 3 for m, _, _ in segs):
        # Dream hands the 4 text message bytes to the decoder as part of the last frame of every super frame: take them off (10 frames per super frame at 24 kHz)
        stripped = []
        for mode, rate, frames in segs:
            fr = [(crc, data[:-4] if i % 10 == 9 and len(data) > 8 else data) for i, (crc, data) in enumerate(frames)]
            stripped.append([mode, rate, fr])
        write_log(os.path.join(out, name + '_notext.log'), stripped)
        run_refs(name + '_notext', stripped)
