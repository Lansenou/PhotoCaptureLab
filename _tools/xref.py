import sys, struct, bisect
import numpy as np, pefile, capstone

# Usage: xref.py <dll> <out.txt> <needle> [<needle> ...]
# For each ASCII needle string, find RIP-relative references in executable
# sections, resolve the containing function through .pdata, and disassemble it.
dll, out = sys.argv[1], sys.argv[2]
needles = [s.encode() for s in sys.argv[3:]]
pe = pefile.PE(dll, fast_load=True)
pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXCEPTION']])
base = pe.OPTIONAL_HEADER.ImageBase
data = pe.__data__

def off_to_rva(off):
    for s in pe.sections:
        if s.PointerToRawData <= off < s.PointerToRawData + s.SizeOfRawData:
            return off - s.PointerToRawData + s.VirtualAddress
funcs = sorted((e.struct.BeginAddress, e.struct.EndAddress) for e in pe.DIRECTORY_ENTRY_EXCEPTION)
starts = [f[0] for f in funcs]

def func_of(rva):
    i = bisect.bisect_right(starts, rva) - 1
    if i >= 0 and funcs[i][0] <= rva < funcs[i][1]:
        return funcs[i]

text = [s for s in pe.sections if s.Characteristics & 0x20000000]
md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
f = open(out, 'w')
done = set()
for n in needles:
    soff = int(n, 16) if n.startswith(b"0x") else bytes(data).find(n + b'\x00')
    if soff < 0:
        print('missing', n); continue
    target = soff if n.startswith(b"0x") else off_to_rva(soff)
    for s in text:
        raw = np.frombuffer(data, dtype=np.uint8, count=s.SizeOfRawData, offset=s.PointerToRawData)
        for a in range(4):
            cnt = (len(raw) - a) // 4
            d = raw[a:a + cnt * 4].view('<i4').astype(np.int64)
            rvas = s.VirtualAddress + a + np.arange(cnt, dtype=np.int64) * 4
            hits = np.concatenate([np.nonzero(rvas + 4 + k + d == target)[0] for k in (0, 1, 4)])
            for h in hits:
                ref = int(rvas[h])
                fn = func_of(ref)
                print(n.decode(), 'ref', hex(ref), 'func', fn and hex(fn[0]))
                if fn and fn not in done:
                    done.add(fn)
                    so = fn[0] - s.VirtualAddress + s.PointerToRawData
                    code = bytes(data[so:so + fn[1] - fn[0]])
                    f.write('\n==== func %x-%x (refs "%s")\n' % (fn[0], fn[1], n.decode()))
                    for ins in md.disasm(code, fn[0]):
                        f.write('%x: %s %s\n' % (ins.address, ins.mnemonic, ins.op_str))
f.close()
