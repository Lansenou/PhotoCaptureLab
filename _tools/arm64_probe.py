import ctypes, sys, bisect
from ctypes import wintypes as W
import pefile, capstone
from capstone import arm64_const as A64

# Usage: arm64_probe.py <UnityPlayer.dll> <pdb dir>
# Enumerates Unity::PhotoCapture::* functions from the PDB, disassembles each (ARM64), and
# prints accesses to s_PhotoModeState / s_ActivateCaptureInstance (ADRP + LDR/STR/ADD pairs),
# immediates moved next to them, and BL targets with symbol names.
dll, pdbdir = sys.argv[1], sys.argv[2]
dh = ctypes.WinDLL('dbghelp.dll')
proc = ctypes.c_void_p(0x5151)
dh.SymSetOptions(0x2 | 0x4)
dh.SymInitializeW.argtypes = [ctypes.c_void_p, W.LPCWSTR, W.BOOL]
dh.SymInitializeW(proc, pdbdir, False)
dh.SymLoadModuleExW.restype = ctypes.c_uint64
dh.SymLoadModuleExW.argtypes = [ctypes.c_void_p, W.HANDLE, W.LPCWSTR, W.LPCWSTR, ctypes.c_uint64, W.DWORD, ctypes.c_void_p, W.DWORD]
BASE = 0x180000000
dh.SymLoadModuleExW(proc, None, dll, None, BASE, 0x10000000, None, 0)

class SI(ctypes.Structure):
    _fields_ = [('SizeOfStruct', W.ULONG), ('TypeIndex', W.ULONG), ('Reserved', ctypes.c_uint64 * 2),
                ('Index', W.ULONG), ('Size', W.ULONG), ('ModBase', ctypes.c_uint64), ('Flags', W.ULONG),
                ('Value', ctypes.c_uint64), ('Address', ctypes.c_uint64), ('Register', W.ULONG),
                ('Scope', W.ULONG), ('Tag', W.ULONG), ('NameLen', W.ULONG), ('MaxNameLen', W.ULONG),
                ('Name', ctypes.c_wchar * 1)]

syms = {}
CB = ctypes.WINFUNCTYPE(W.BOOL, ctypes.POINTER(SI), W.ULONG, ctypes.c_void_p)
def collect(p, size, ctx):
    s = p.contents
    n = ctypes.wstring_at(ctypes.addressof(s) + SI.Name.offset, s.NameLen).rstrip(chr(0))
    syms[n] = (s.Address - BASE, size)
    return True
cb = CB(collect)
dh.SymEnumSymbolsW.argtypes = [ctypes.c_void_p, ctypes.c_uint64, W.LPCWSTR, CB, ctypes.c_void_p]
dh.SymEnumSymbolsW(proc, BASE, '*PhotoCapture*', cb, None)
dh.SymEnumSymbolsW(proc, BASE, '*PhotoModeEventData*', cb, None)

class SI2(ctypes.Structure):
    _fields_ = SI._fields_[:-1] + [('Name', ctypes.c_wchar * 1000)]
dh.SymFromAddrW.argtypes = [ctypes.c_void_p, ctypes.c_uint64, ctypes.POINTER(ctypes.c_uint64), ctypes.POINTER(SI2)]
def name(rva):
    s = SI2(); s.SizeOfStruct = 88; s.MaxNameLen = 1000; d = ctypes.c_uint64()
    return s.Name if dh.SymFromAddrW(proc, BASE + rva, ctypes.byref(d), ctypes.byref(s)) else hex(rva)

S = syms['Unity::PhotoCapture::s_PhotoModeState'][0]
Aa = syms['Unity::PhotoCapture::s_ActivateCaptureInstance'][0]
print('s_PhotoModeState %x  s_ActivateCaptureInstance %x' % (S, Aa))
print('MarkExitedPlayMode present:', any('MarkExitedPlayMode' in n for n in syms))

pe = pefile.PE(dll, fast_load=True)
pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXCEPTION']])
md = capstone.Cs(capstone.CS_ARCH_ARM64, capstone.CS_MODE_ARM)
md.detail = True
want = [n for n in syms if n.startswith('Unity::PhotoCapture::') and any(k in n for k in
        ('StartPhotoMode', 'StopPhotoMode', 'Dispose', 'DeactivateLowLagCamera', 'MarkExitedPlayMode'))]
want += [n for n in syms if 'PhotoModeEventData' in n and 'HandleEvent' in n]
for n in sorted(set(want), key=lambda k: syms[k][0]):
    rva, size = syms[n]
    if size == 0 or size > 0x4000:
        size = 0x800
    print('\n== %s @%x size %x' % (n, rva, size))
    pages = {}
    for ins in md.disasm(pe.get_data(rva, size), rva):
        ops = ins.operands
        if ins.id == A64.ARM64_INS_ADRP:
            pages[ops[0].reg] = ops[1].imm
            continue
        if ins.id == A64.ARM64_INS_BL:
            t = ops[0].imm
            nm = name(t)
            if 'PhotoCapture' in nm or 'WebCam' in nm or 'Mode' in nm or 'Notify' in nm:
                print('  %x: bl %s' % (ins.address, nm))
            continue
        for op in ops:
            if op.type == A64.ARM64_OP_MEM and op.mem.base in pages:
                tgt = pages[op.mem.base] + op.mem.disp
                if tgt in (S, Aa):
                    print('  %x: %s %s    ; %s' % (ins.address, ins.mnemonic, ins.op_str, 'S' if tgt == S else 'A'))
        if ins.id == A64.ARM64_INS_ADD and len(ops) == 3 and ops[1].type == A64.ARM64_OP_REG and ops[1].reg in pages and ops[2].type == A64.ARM64_OP_IMM:
            tgt = pages[ops[1].reg] + ops[2].imm
            if tgt in (S, Aa):
                print('  %x: %s %s    ; &%s' % (ins.address, ins.mnemonic, ins.op_str, 'S' if tgt == S else 'A'))
        if ins.id in (A64.ARM64_INS_MOV, A64.ARM64_INS_MOVZ, A64.ARM64_INS_CMP) and ops[-1].type == A64.ARM64_OP_IMM and ops[-1].imm in (1, 2, 3):
            print('  %x: %s %s' % (ins.address, ins.mnemonic, ins.op_str))
        if ins.id == A64.ARM64_INS_RET:
            break
