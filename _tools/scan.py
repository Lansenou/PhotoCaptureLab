import struct, sys
import pefile

# Prototype of PhotoCaptureNativeState's runtime scan, run against module files.
# Usage: scan.py <module> [<module> ...]
# Finds "Photo Mode has already been started." in data, the code that references it,
# and the StartPhotoMode guard around that reference:
#   x64:   cmp dword ptr [rip+d], 3 (s_PhotoModeState); cmp qword ptr [rip+d], 0 or a
#          following mov [rip+d], r64 (s_ActivateCaptureInstance)
#   ARM64: adrp/ldr w/cmp #3 (state); adrp/ldr x then cbnz or cmp #0 (active)
NEEDLE = b'Photo Mode has already been started.\0'
WINDOW_BEFORE, WINDOW_AFTER = 0x400, 0x80


def s32(v):
    return v - (1 << 32) if v & 0x80000000 else v


def scan(path):
    pe = pefile.PE(path, fast_load=True)
    arm64 = pe.FILE_HEADER.Machine == 0xAA64
    img = pe.get_memory_mapped_image()
    secs = [(s.VirtualAddress, s.Misc_VirtualSize, s.Characteristics) for s in pe.sections]
    code = [(v, n) for v, n, c in secs if c & 0x20000000]
    strs = []
    for v, n, c in secs:
        if c & 0x20000000:
            continue
        i = img.find(NEEDLE, v, v + n)
        while i >= 0:
            strs.append(i)
            i = img.find(NEEDLE, i + 1, v + n)
    u32 = lambda rva: struct.unpack_from('<I', img, rva)[0]
    refs = []
    for v, n in code:
        if arm64:
            for rva in range(v, v + n - 4, 4):
                w = u32(rva)
                if (w & 0x9F000000) != 0x90000000:
                    continue
                page = adrp_page(rva, w)
                for st in strs:
                    if page != st & ~0xFFF:
                        continue
                    for k in range(1, 9):
                        a = u32(rva + 4 * k)
                        if (a & 0xFFC00000) == 0x91000000 and (a >> 5) & 0x1F == w & 0x1F and (a >> 10) & 0xFFF == st & 0xFFF:
                            refs.append(rva + 4 * k)
    if not arm64:
        # every lea r64, [rip+d]
        import numpy as np
        arr = np.frombuffer(img, dtype=np.uint8)
        for v, n in code:
            seg = arr[v:v + n]
            cand = np.nonzero((seg[1:-6] == 0x8D) & ((seg[2:-5] & 0xC7) == 0x05) & ((seg[:-7] & 0xFB) == 0x48))[0]
            for c in cand:
                ins = v + int(c)
                d = s32(u32(ins + 3))
                if ins + 7 + d in strs:
                    refs.append(ins)
    out = []
    for ref in refs:
        lo, hi = ref - WINDOW_BEFORE, ref + WINDOW_AFTER
        out.append((ref, guard_arm64(u32, lo, hi) if arm64 else guard_x64(img, u32, lo, hi)))
    return pe, strs, out


def adrp_page(rva, w):
    pages = (((w >> 5) & 0x7FFFF) << 2) | ((w >> 29) & 3)
    if pages & 0x100000:
        pages -= 0x200000
    return (rva & ~0xFFF) + (pages << 12)


def guard_x64(img, u32, lo, hi):
    states, actives, stores = set(), set(), set()
    for p in range(lo, hi):
        b = img[p:p + 8]
        if b[0] == 0x83 and b[1] == 0x3D and b[6] == 3:
            states.add(p + 7 + s32(u32(p + 2)))
        if b[0] == 0x48 and b[1] == 0x83 and b[2] == 0x3D and b[7] == 0:
            actives.add(p + 8 + s32(u32(p + 3)))
        if b[0] in (0x48, 0x4C) and b[1] == 0x89 and (b[2] & 0xC7) == 0x05:
            stores.add(p + 7 + s32(u32(p + 3)))
    return {'S': sorted(states), 'A cmp0': sorted(actives), 'A store': sorted(stores)}


def guard_arm64(u32, lo, hi):
    states, actives, stores = set(), set(), set()
    adrp = {}
    for p in range(lo & ~3, hi, 4):
        w = u32(p)
        if (w & 0x9F000000) == 0x90000000:
            adrp[w & 0x1F] = adrp_page(p, w)
            continue
        op = w & 0xFFC00000
        base = (w >> 5) & 0x1F
        if op in (0xB9400000, 0xF9400000, 0xF9000000) and base in adrp:
            tgt = adrp[base] + ((w >> 10) & 0xFFF) * (4 if op == 0xB9400000 else 8)
            rt = w & 0x1F
            nxt = u32(p + 4)
            if op == 0xB9400000 and nxt == (0x71000C1F | (rt << 5)):
                states.add(tgt)
            elif op == 0xF9400000 and ((nxt & 0xFF00001F) == (0xB5000000 | rt) or nxt == (0xF100001F | (rt << 5))):
                actives.add(tgt)
            elif op == 0xF9000000:
                stores.add(tgt)
    return {'S': sorted(states), 'A cmp0': sorted(actives), 'A store': sorted(stores)}


for path in sys.argv[1:]:
    pe, strs, out = scan(path)
    print(path.split('Editor/')[0].rsplit('/', 2)[-2], path.split('/Editor/', 1)[1][-70:])
    print('  strings', [hex(s) for s in strs])
    for ref, g in out:
        print('  ref %x' % ref, {k: [hex(x) for x in v] for k, v in g.items()})
