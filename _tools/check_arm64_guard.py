import struct, sys
import pefile

# Line-for-line port of PhotoCaptureNativeState.Arm64GuardMatches, run against the module file.
# Usage: check_arm64_guard.py <UnityPlayer.dll> <stamp> <size> <guardRva> <stateRva> <activeRva> <adrpRva>
dll = sys.argv[1]
stamp, size, guard, state, active, adrp_rva = (int(x, 16) for x in sys.argv[2:])
pe = pefile.PE(dll, fast_load=True)
u32 = lambda rva: struct.unpack('<I', pe.get_data(rva, 4))[0]
ok_id = pe.FILE_HEADER.TimeDateStamp == stamp and pe.OPTIONAL_HEADER.SizeOfImage == size
adrp, ldr, cmp = u32(adrp_rva), u32(guard), u32(guard + 4)
ok = (adrp & 0x9F000000) == 0x90000000 and (ldr & 0xFFC00000) == 0xB9400000
base_reg, value_reg = adrp & 0x1F, ldr & 0x1F
ok = ok and ((ldr >> 5) & 0x1F) == base_reg and cmp == (0x71000C1F | (value_reg << 5))
pages = (((adrp >> 5) & 0x7FFFF) << 2) | ((adrp >> 29) & 0x3)
if pages & 0x100000:
    pages -= 0x200000
target = (adrp_rva & ~0xFFF) + (pages << 12) + ((ldr >> 10) & 0xFFF) * 4
print('identity', ok_id, 'encoding', ok, 'target %x state %x' % (target, state), 'MATCH' if ok_id and ok and target == state else 'FAIL')
