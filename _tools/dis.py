import sys, bisect
import pefile, capstone

# Usage: dis.py <dll> <rva> [<rva> ...]  -> disassemble the .pdata function containing each RVA.
pe = pefile.PE(sys.argv[1], fast_load=True)
pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXCEPTION']])
funcs = sorted((e.struct.BeginAddress, e.struct.EndAddress) for e in pe.DIRECTORY_ENTRY_EXCEPTION)
starts = [f[0] for f in funcs]
md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
for a in sys.argv[2:]:
    rva = int(a, 16)
    i = bisect.bisect_right(starts, rva) - 1
    b, e = funcs[i]
    code = pe.get_data(b, e - b)
    print('==== func %x-%x' % (b, e))
    for ins in md.disasm(code, b):
        print('%x: %s %s' % (ins.address, ins.mnemonic, ins.op_str))
