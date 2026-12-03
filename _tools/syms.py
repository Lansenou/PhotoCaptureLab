import ctypes, sys
from ctypes import wintypes as W

# Usage: syms.py <dll> <pdb dir> <rva> [<rva> ...] -> nearest public symbol for each RVA via dbghelp.
dll, pdbdir = sys.argv[1], sys.argv[2]
dh = ctypes.WinDLL('dbghelp.dll')
proc = ctypes.c_void_p(0x1234)
dh.SymSetOptions(0x2 | 0x4)  # UNDNAME | DEFERRED_LOADS
dh.SymInitializeW.argtypes = [ctypes.c_void_p, W.LPCWSTR, W.BOOL]
dh.SymInitializeW(proc, pdbdir, False)
dh.SymLoadModuleExW.restype = ctypes.c_uint64
dh.SymLoadModuleExW.argtypes = [ctypes.c_void_p, W.HANDLE, W.LPCWSTR, W.LPCWSTR, ctypes.c_uint64, W.DWORD, ctypes.c_void_p, W.DWORD]
base = 0x180000000
dh.SymLoadModuleExW(proc, None, dll, None, base, 0x10000000, None, 0)

class SYMBOL_INFOW(ctypes.Structure):
    _fields_ = [('SizeOfStruct', W.ULONG), ('TypeIndex', W.ULONG), ('Reserved', ctypes.c_uint64 * 2),
                ('Index', W.ULONG), ('Size', W.ULONG), ('ModBase', ctypes.c_uint64), ('Flags', W.ULONG),
                ('Value', ctypes.c_uint64), ('Address', ctypes.c_uint64), ('Register', W.ULONG),
                ('Scope', W.ULONG), ('Tag', W.ULONG), ('NameLen', W.ULONG), ('MaxNameLen', W.ULONG),
                ('Name', ctypes.c_wchar * 2000)]
dh.SymFromAddrW.argtypes = [ctypes.c_void_p, ctypes.c_uint64, ctypes.POINTER(ctypes.c_uint64), ctypes.POINTER(SYMBOL_INFOW)]
for a in sys.argv[3:]:
    s = SYMBOL_INFOW(); s.SizeOfStruct = 88; s.MaxNameLen = 2000
    disp = ctypes.c_uint64()
    ok = dh.SymFromAddrW(proc, base + int(a, 16), ctypes.byref(disp), ctypes.byref(s))
    print(a, (s.Name + ' +0x%x' % disp.value) if ok else 'no symbol (err %d)' % ctypes.GetLastError())
