using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace PhotoCaptureLab
{
    /// <summary>
    /// A PE module, loaded in this process or read from a file, addressed by RVA.
    /// </summary>
    public sealed class ModuleImage
    {
        public const ushort MachineX64 = 0x8664, MachineArm64 = 0xAA64;
        const uint Code = 0x20000000, InitializedData = 0x40, Discardable = 0x02000000, Writable = 0x80000000;

        public readonly struct Section
        {
            public readonly uint Rva, Size, Characteristics;

            public Section(uint rva, uint size, uint characteristics)
            {
                Rva = rva;
                Size = size;
                Characteristics = characteristics;
            }

            public bool IsCode => (Characteristics & Code) != 0;
            public bool IsConstData => (Characteristics & (Code | Discardable)) == 0 && (Characteristics & InitializedData) != 0;
            public bool IsWritableData => (Characteristics & (Code | Writable)) == Writable;
            public bool Contains(uint rva) => rva >= Rva && rva - Rva < Size;
        }

        public readonly ushort Machine;
        public readonly Section[] Sections;
        readonly Func<uint, int, byte[]> m_Read;

        ModuleImage(byte[] headers, Func<uint, int, byte[]> read)
        {
            var nt = BitConverter.ToInt32(headers, 0x3C);
            Machine = BitConverter.ToUInt16(headers, nt + 4);
            var count = BitConverter.ToUInt16(headers, nt + 6);
            var table = nt + 24 + BitConverter.ToUInt16(headers, nt + 20);
            Sections = new Section[count];
            for (var i = 0; i < count; i++)
            {
                var s = table + i * 40;
                Sections[i] = new Section(BitConverter.ToUInt32(headers, s + 12), BitConverter.ToUInt32(headers, s + 8), BitConverter.ToUInt32(headers, s + 36));
            }
            m_Read = read;
        }

        /// <summary>A module mapped in this process, for example from GetModuleHandle.</summary>
        public static ModuleImage FromLoadedModule(IntPtr module)
        {
            var headers = new byte[0x1000];
            Marshal.Copy(module, headers, 0, headers.Length);
            return new ModuleImage(headers, (rva, count) =>
            {
                var bytes = new byte[count];
                Marshal.Copy(new IntPtr(module.ToInt64() + rva), bytes, 0, count);
                return bytes;
            });
        }

        /// <summary>A module file's bytes, mapped as the loader would; bytes past a section's file data read as zero.</summary>
        public static ModuleImage FromFile(byte[] file)
        {
            var nt = BitConverter.ToInt32(file, 0x3C);
            var table = nt + 24 + BitConverter.ToUInt16(file, nt + 20);
            var raw = new Dictionary<uint, (uint Offset, uint Size)>();
            for (var i = 0; i < BitConverter.ToUInt16(file, nt + 6); i++)
            {
                var s = table + i * 40;
                raw[BitConverter.ToUInt32(file, s + 12)] = (BitConverter.ToUInt32(file, s + 20), BitConverter.ToUInt32(file, s + 16));
            }
            ModuleImage image = null;
            image = new ModuleImage(file, (rva, count) =>
            {
                var section = image.Sections.First(s => s.Contains(rva));
                var (offset, size) = raw[section.Rva];
                var bytes = new byte[count];
                var inFile = (long)size - (rva - section.Rva);
                if (inFile > 0)
                {
                    Buffer.BlockCopy(file, (int)(offset + rva - section.Rva), bytes, 0, (int)Math.Min(count, inFile));
                }
                return bytes;
            });
            return image;
        }

        /// <summary>count bytes at rva; the range must lie in one section.</summary>
        public byte[] Read(uint rva, int count) => m_Read(rva, count);

        public Section? SectionOf(uint rva)
        {
            foreach (var s in Sections)
            {
                if (s.Contains(rva))
                {
                    return s;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Finds Unity::PhotoCapture::s_PhotoModeState and s_ActivateCaptureInstance in a Unity
    /// module without symbols or a per-build table. StartPhotoMode loads the message
    /// "Photo Mode has already been started." in the branch its guard jumps to, so the guard is
    /// in the code just before the instruction that references that string:
    ///   x64:   cmp dword ptr [rip+d], 3            the state
    ///          cmp qword ptr [rip+d], 0             the owner, when present
    ///          mov qword ptr [rip+d], r64           the owner store
    ///   ARM64: adrp xN; ldr wT, [xN, #o]; cmp wT, #3                the state
    ///          adrp xN; ldr xT, [xN, #o]; cbnz xT or cmp xT, #0     the owner, when present
    ///          adrp xN; str xT, [xN, #o]                            the owner store
    /// The owner is the compared address that is also stored, or the only stored address when
    /// nothing is compared. A result needs exactly one state and one owner, both in writable data,
    /// and every reference to the string must agree.
    /// Checked against PDB symbols for 2022.3.32f1, 2022.3.62f3, 6000.3.28f1 and 6000.5.0b6
    /// Editors and Win64 players and 2022.3.32f1 UWP ARM64 and x64 Master and Release players.
    /// Unoptimized UWP Debug players use another code shape and are not found.
    /// </summary>
    public static class PhotoCaptureGuardScan
    {
        static readonly byte[] Needle = Encoding.ASCII.GetBytes("Photo Mode has already been started.\0");
        const int WindowBefore = 0x400, WindowAfter = 0x80, Step = 1 << 20, Overlap = 64;

        public static bool TryFind(ModuleImage image, out uint stateRva, out uint activeRva, out string reason)
        {
            stateRva = activeRva = 0;
            var arm64 = image.Machine == ModuleImage.MachineArm64;
            if (!arm64 && image.Machine != ModuleImage.MachineX64)
            {
                reason = $"machine 0x{image.Machine:X4} is not x64 or ARM64";
                return false;
            }
            var strings = FindStrings(image);
            if (strings.Count == 0)
            {
                reason = "PhotoCapture message string not found";
                return false;
            }
            var references = arm64 ? FindArm64References(image, strings) : FindX64References(image, strings);
            var results = new HashSet<(uint, uint)>();
            foreach (var reference in references)
            {
                if (reference < WindowBefore)
                {
                    continue;
                }
                var start = reference - WindowBefore;
                var window = image.Read(start, WindowBefore + WindowAfter);
                if (arm64 ? Arm64Guard(window, start, out var state, out var active) : X64Guard(window, start, out state, out active))
                {
                    results.Add((state, active));
                }
            }
            if (results.Count != 1)
            {
                reason = $"{references.Count} string references gave {results.Count} distinct guards";
                return false;
            }
            (stateRva, activeRva) = results.First();
            if (image.SectionOf(stateRva)?.IsWritableData != true || image.SectionOf(activeRva)?.IsWritableData != true)
            {
                reason = $"guard targets 0x{stateRva:X} and 0x{activeRva:X} are not both in writable data";
                return false;
            }
            reason = null;
            return true;
        }

        static IEnumerable<(byte[] Data, uint Rva, int Limit)> Chunks(ModuleImage image, ModuleImage.Section section)
        {
            for (uint offset = 0; offset < section.Size; offset += Step)
            {
                var length = (int)Math.Min(Step + Overlap, section.Size - offset);
                yield return (image.Read(section.Rva + offset, length), section.Rva + offset, Math.Min(Step, length));
            }
        }

        static HashSet<uint> FindStrings(ModuleImage image)
        {
            var found = new HashSet<uint>();
            foreach (var section in image.Sections.Where(s => s.IsConstData))
            {
                foreach (var (data, rva, limit) in Chunks(image, section))
                {
                    for (var i = 0; i < limit && i + Needle.Length <= data.Length; i++)
                    {
                        if (data[i] == Needle[0] && Matches(data, i))
                        {
                            found.Add(rva + (uint)i);
                        }
                    }
                }
            }
            return found;
        }

        static bool Matches(byte[] data, int at)
        {
            for (var k = 1; k < Needle.Length; k++)
            {
                if (data[at + k] != Needle[k])
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>lea r64, [rip+d] that addresses one of the strings.</summary>
        static List<uint> FindX64References(ModuleImage image, HashSet<uint> strings)
        {
            var found = new List<uint>();
            foreach (var section in image.Sections.Where(s => s.IsCode))
            {
                foreach (var (data, rva, limit) in Chunks(image, section))
                {
                    for (var i = 0; i < limit && i + 7 <= data.Length; i++)
                    {
                        if (data[i + 1] == 0x8D && (data[i] & 0xFB) == 0x48 && (data[i + 2] & 0xC7) == 0x05
                            && strings.Contains(RipTarget(data, i, rva, 3, 7)))
                        {
                            found.Add(rva + (uint)i);
                        }
                    }
                }
            }
            return found;
        }

        /// <summary>adrp xN, page; then within 8 instructions add xM, xN, #offset.</summary>
        static List<uint> FindArm64References(ModuleImage image, HashSet<uint> strings)
        {
            var pages = new HashSet<long>(strings.Select(s => (long)(s & ~0xFFFu)));
            var found = new List<uint>();
            foreach (var section in image.Sections.Where(s => s.IsCode))
            {
                foreach (var (data, rva, limit) in Chunks(image, section))
                {
                    for (var i = 0; i < limit && i + 36 <= data.Length; i += 4)
                    {
                        var adrp = BitConverter.ToUInt32(data, i);
                        if ((adrp & 0x9F000000) != 0x90000000 || !pages.Contains(AdrpPage(rva + (uint)i, adrp)))
                        {
                            continue;
                        }
                        var page = (uint)AdrpPage(rva + (uint)i, adrp);
                        for (var k = 1; k <= 8; k++)
                        {
                            var add = BitConverter.ToUInt32(data, i + 4 * k);
                            if ((add & 0xFFC00000) == 0x91000000 && ((add >> 5) & 0x1F) == (adrp & 0x1F)
                                && strings.Contains(page + ((add >> 10) & 0xFFF)))
                            {
                                found.Add(rva + (uint)(i + 4 * k));
                            }
                        }
                    }
                }
            }
            return found;
        }

        static bool X64Guard(byte[] w, uint rva, out uint state, out uint active)
        {
            var states = new HashSet<uint>();
            var compared = new HashSet<uint>();
            var stored = new HashSet<uint>();
            for (var i = 0; i + 8 <= w.Length; i++)
            {
                if (w[i] == 0x83 && w[i + 1] == 0x3D && w[i + 6] == 3)
                {
                    states.Add(RipTarget(w, i, rva, 2, 7));
                }
                if (w[i] == 0x48 && w[i + 1] == 0x83 && w[i + 2] == 0x3D && w[i + 7] == 0)
                {
                    compared.Add(RipTarget(w, i, rva, 3, 8));
                }
                if ((w[i] & 0xFB) == 0x48 && w[i + 1] == 0x89 && (w[i + 2] & 0xC7) == 0x05)
                {
                    stored.Add(RipTarget(w, i, rva, 3, 7));
                }
            }
            return Pick(states, compared, stored, out state, out active);
        }

        static bool Arm64Guard(byte[] w, uint rva, out uint state, out uint active)
        {
            var states = new HashSet<uint>();
            var compared = new HashSet<uint>();
            var stored = new HashSet<uint>();
            var pages = new long?[32];
            for (var i = 0; i + 8 <= w.Length; i += 4)
            {
                var ins = BitConverter.ToUInt32(w, i);
                if ((ins & 0x9F000000) == 0x90000000)
                {
                    pages[ins & 0x1F] = AdrpPage(rva + (uint)i, ins);
                    continue;
                }
                var op = ins & 0xFFC00000;
                var page = pages[(ins >> 5) & 0x1F];
                if (page == null || (op != 0xB9400000 && op != 0xF9400000 && op != 0xF9000000))
                {
                    continue;
                }
                var target = (uint)(page.Value + ((ins >> 10) & 0xFFF) * (op == 0xB9400000 ? 4 : 8));
                var rt = ins & 0x1F;
                var next = BitConverter.ToUInt32(w, i + 4);
                if (op == 0xB9400000 && next == (0x71000C1Fu | (rt << 5)))
                {
                    states.Add(target);
                }
                else if (op == 0xF9400000 && ((next & 0xFF00001F) == (0xB5000000u | rt) || next == (0xF100001Fu | (rt << 5))))
                {
                    compared.Add(target);
                }
                else if (op == 0xF9000000)
                {
                    stored.Add(target);
                }
            }
            return Pick(states, compared, stored, out state, out active);
        }

        static bool Pick(HashSet<uint> states, HashSet<uint> compared, HashSet<uint> stored, out uint state, out uint active)
        {
            state = active = 0;
            if (compared.Count > 0)
            {
                stored.IntersectWith(compared);
            }
            if (states.Count != 1 || stored.Count != 1)
            {
                return false;
            }
            state = states.First();
            active = stored.First();
            return state != active;
        }

        static uint RipTarget(byte[] data, int instruction, uint rva, int displacementAt, int length) =>
            (uint)(rva + instruction + length + BitConverter.ToInt32(data, instruction + displacementAt));

        /// <summary>ADRP immediate: immhi bits 23..5, immlo bits 30..29, a signed 21-bit page count.</summary>
        static long AdrpPage(uint rva, uint adrp)
        {
            long pages = (((adrp >> 5) & 0x7FFFF) << 2) | ((adrp >> 29) & 0x3);
            if ((pages & 0x100000) != 0)
            {
                pages -= 0x200000;
            }
            return (rva & ~0xFFFL) + (pages << 12);
        }
    }
}
