import ctypes, sys
from ctypes import wintypes as W
import numpy as np, pefile

# Usage: table.py <module> <pdb dir>
# Emits one C# table row identifying the module build (TimeDateStamp, SizeOfImage)
# and the RVAs of the two StartPhotoMode guard instructions:
#   cmp dword ptr [rip+d], 3   -> s_PhotoModeState
#   cmp qword ptr [rip+d], 0   -> s_ActivateCaptureInstance
mod, pdbdir = sys.argv[1], sys.argv[2]
dh = ctypes.WinDLL('dbghelp.dll')
proc = ctypes.c_void_p(0x4321)
dh.SymSetOptions(0x2 | 0x4)
dh.SymInitializeW.argtypes = [ctypes.c_void_p, W.LPCWSTR, W.BOOL]
dh.SymInitializeW(proc, pdbdir, False)
dh.SymLoadModuleExW.restype = ctypes.c_uint64
dh.SymLoadModuleExW.argtypes = [ctypes.c_void_p, W.HANDLE, W.LPCWSTR, W.LPCWSTR, ctypes.c_uint64, W.DWORD, ctypes.c_void_p, W.DWORD]
BASE = 0x180000000
dh.SymLoadModuleExW(proc, None, mod, None, BASE, 0x10000000, None, 0)

class SI(ctypes.Structure):
    _fields_ = [('SizeOfStruct', W.ULONG), ('TypeIndex', W.ULONG), ('Reserved', ctypes.c_uint64 * 2),
                ('Index', W.ULONG), ('Size', W.ULONG), ('ModBase', ctypes.c_uint64), ('Flags', W.ULONG),
                ('Value', ctypes.c_uint64), ('Address', ctypes.c_uint64), ('Register', W.ULONG),
                ('Scope', W.ULONG), ('Tag', W.ULONG), ('NameLen', W.ULONG), ('MaxNameLen', W.ULONG),
                ('Name', ctypes.c_wchar * 2000)]
dh.SymFromNameW.argtypes = [ctypes.c_void_p, W.LPCWSTR, ctypes.POINTER(SI)]

def addr(name):
    s = SI(); s.SizeOfStruct = 88; s.MaxNameLen = 2000
    return s.Address - BASE if dh.SymFromNameW(proc, name, ctypes.byref(s)) else None

S = addr('Unity::PhotoCapture::s_PhotoModeState')
A = addr('Unity::PhotoCapture::s_ActivateCaptureInstance')
pe = pefile.PE(mod, fast_load=True)
data = pe.__data__

def find(target, prefix, imm):
    out = []
    for s in pe.sections:
        if not s.Characteristics & 0x20000000:
            continue
        raw = np.frombuffer(data, dtype=np.uint8, count=s.SizeOfRawData, offset=s.PointerToRawData)
        for a in range(4):
            cnt = (len(raw) - a) // 4
            d = raw[a:a + cnt * 4].view('<i4').astype(np.int64)
            rvas = s.VirtualAddress + a + np.arange(cnt, dtype=np.int64) * 4
            for h in np.nonzero(rvas + 5 + d == target)[0]:
                disp = int(rvas[h])
                ins = disp - len(prefix)
                if pe.get_data(ins, len(prefix)) == prefix and pe.get_data(disp + 4, 1) == bytes([imm]):
                    out.append(ins)
    return sorted(out)

def find_arm64():
    # In StartPhotoMode: adrp xN, page(S); ldr wT, [xN, #off(S)]; cmp wT, #3
    import capstone
    from capstone import arm64_const as C
    start = addr('Unity::PhotoCapture::StartPhotoMode')
    md = capstone.Cs(capstone.CS_ARCH_ARM64, capstone.CS_MODE_ARM)
    md.detail = True
    adrp = {}
    prev = None
    for ins in md.disasm(pe.get_data(start, 0x400), start):
        ops = ins.operands
        if ins.id == C.ARM64_INS_ADRP:
            adrp[ops[0].reg] = (ins.address, ops[1].imm)
        elif (prev is not None and ins.id == C.ARM64_INS_CMP and ops[-1].type == C.ARM64_OP_IMM
              and ops[-1].imm == 3 and ops[0].reg == prev[1]):
            return prev[0], prev[2]
        prev = None
        if ins.id == C.ARM64_INS_LDR and ops[1].type == C.ARM64_OP_MEM and ops[1].mem.base in adrp:
            a_rva, page = adrp[ops[1].mem.base]
            if page + ops[1].mem.disp == S:
                prev = (a_rva, ops[0].reg, ins.address)
        if ins.id == C.ARM64_INS_RET:
            break
    return None

print('// %s' % mod)
if pe.FILE_HEADER.Machine == 0xAA64:
    hit = find_arm64()
    print('// ARM64 s_PhotoModeState %s, s_ActivateCaptureInstance %s, adrp/ldr guard %s'
          % (S and hex(S), A and hex(A), hit and [hex(x) for x in hit]))
    if hit and A:
        print('new Build(0x%08X, 0x%08X, 0x%X, 0x%X, 0x%X, 0x%X),'
              % (pe.FILE_HEADER.TimeDateStamp, pe.OPTIONAL_HEADER.SizeOfImage, hit[1], S, A, hit[0]))
    sys.exit(0)
cs = find(S, b'\x83\x3d', 3)
ca = find(A, b'\x48\x83\x3d', 0)
print('// s_PhotoModeState %s, s_ActivateCaptureInstance %s, cmp S==3 at %s, cmp A==0 at %s'
      % (S and hex(S), A and hex(A), [hex(x) for x in cs], [hex(x) for x in ca]))
if len(cs) == 1 and A:
    print('new Build(0x%08X, 0x%08X, 0x%X, 0x%X, 0x%X),' % (pe.FILE_HEADER.TimeDateStamp, pe.OPTIONAL_HEADER.SizeOfImage, cs[0], S, A))
