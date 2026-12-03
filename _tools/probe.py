import ctypes, sys, bisect, re
from ctypes import wintypes as W
import pefile, capstone

# Usage: probe.py <dll> <pdb dir>
# Resolves Unity::PhotoCapture symbols through the shipped PDB and prints every
# instruction in the state-machine functions that touches s_PhotoModeState,
# s_ActivateCaptureInstance, or calls a function (to spot the WebCam mode setter).
dll, pdbdir = sys.argv[1], sys.argv[2]
dh = ctypes.WinDLL('dbghelp.dll')
proc = ctypes.c_void_p(0x1234)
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
                ('Name', ctypes.c_wchar * 2000)]
dh.SymFromNameW.argtypes = [ctypes.c_void_p, W.LPCWSTR, ctypes.POINTER(SI)]
dh.SymFromAddrW.argtypes = [ctypes.c_void_p, ctypes.c_uint64, ctypes.POINTER(ctypes.c_uint64), ctypes.POINTER(SI)]

def addr(name):
    s = SI(); s.SizeOfStruct = 88; s.MaxNameLen = 2000
    return s.Address - BASE if dh.SymFromNameW(proc, name, ctypes.byref(s)) else None

def name(rva):
    s = SI(); s.SizeOfStruct = 88; s.MaxNameLen = 2000; d = ctypes.c_uint64()
    return s.Name if dh.SymFromAddrW(proc, BASE + rva, ctypes.byref(d), ctypes.byref(s)) else '?'

pe = pefile.PE(dll, fast_load=True)
pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXCEPTION']])
funcs = sorted((e.struct.BeginAddress, e.struct.EndAddress) for e in pe.DIRECTORY_ENTRY_EXCEPTION)
starts = [f[0] for f in funcs]
md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)

S = addr('Unity::PhotoCapture::s_PhotoModeState')
A = addr('Unity::PhotoCapture::s_ActivateCaptureInstance')
print('file', dll)
print('s_PhotoModeState rva', S and hex(S), ' s_ActivateCaptureInstance rva', A and hex(A))
for fn in ['StartPhotoMode', 'StopPhotoMode', 'Dispose', 'DeactivateLowLagCamera', 'MarkExitedPlayMode']:
    rva = addr('Unity::PhotoCapture::' + fn)
    print('\n== Unity::PhotoCapture::%s rva %s' % (fn, rva and hex(rva)))
    if rva is None:
        continue
    b, e = funcs[bisect.bisect_right(starts, rva) - 1]
    for ins in md.disasm(pe.get_data(b, e - b), b):
        m = re.search(r'\[rip ([+-]) 0x([0-9a-f]+)\]', ins.op_str)
        tgt = None
        if m:
            tgt = ins.address + ins.size + (1 if m.group(1) == '+' else -1) * int(m.group(2), 16)
        if tgt in (S, A):
            print('  %x: %s %s    ; %s' % (ins.address, ins.mnemonic, ins.op_str, 'S' if tgt == S else 'A'))
        elif ins.mnemonic == 'call' and ins.op_str.startswith('0x'):
            t = int(ins.op_str, 16)
            n = name(t)
            if 'PhotoCapture' in n or 'SetOrientation' in n or 'Mode' in n:
                print('  %x: call %s' % (ins.address, n))
        elif ins.mnemonic in ('cmp', 'mov') and 'edx, 1' == ins.op_str or ins.op_str == 'edx, edx' and ins.mnemonic == 'xor':
            print('  %x: %s %s' % (ins.address, ins.mnemonic, ins.op_str))
