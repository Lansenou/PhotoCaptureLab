using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PhotoCaptureLab
{
    /// <summary>
    /// Asks Windows which apps are using the webcam right now, without opening the camera.
    /// Windows' CapabilityAccessManager writes LastUsedTimeStart when an app starts streaming
    /// and LastUsedTimeStop when it stops, under
    ///   HKCU\...\CapabilityAccessManager\ConsentStore\webcam\NonPackaged\&lt;exe path with # for \&gt;
    ///   HKCU\...\CapabilityAccessManager\ConsentStore\webcam\&lt;package family name&gt;
    /// The Settings privacy page shows "Currently in use" from the same records. Start set with
    /// Stop zero means the app holds the camera. Entries from this process are ignored.
    /// Uses advapi32 directly because Microsoft.Win32.Registry is not in the .NET Standard 2.1 profile.
    /// </summary>
    public static class CameraUsage
    {
        const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";
        static readonly UIntPtr HKEY_CURRENT_USER = (UIntPtr)0x80000001u;
        const int KEY_READ = 0x20019;

        /// <summary>Always empty on UWP (HoloLens): advapi32 and this key are not guaranteed inside the app container.</summary>
        public static List<string> OtherAppsUsingCamera()
        {
            var users = new List<string>();
#if UNITY_WSA && !UNITY_EDITOR
            return users;
#else
            var self = Process.GetCurrentProcess().MainModule?.FileName ?? "";
            foreach (var name in SubKeys(Root))
            {
                if (name != "NonPackaged")
                {
                    AddIfInUse(Root + "\\" + name, name, users);
                    continue;
                }
                foreach (var app in SubKeys(Root + "\\NonPackaged"))
                {
                    var path = app.Replace('#', '\\');
                    if (!string.Equals(path, self, StringComparison.OrdinalIgnoreCase))
                    {
                        AddIfInUse(Root + "\\NonPackaged\\" + app, path, users);
                    }
                }
            }
            return users;
#endif
        }

        static void AddIfInUse(string keyPath, string label, List<string> users)
        {
            if (RegOpenKeyExW(HKEY_CURRENT_USER, keyPath, 0, KEY_READ, out var key) != 0)
            {
                return;
            }
            try
            {
                if (ReadQword(key, "LastUsedTimeStart") != 0 && ReadQword(key, "LastUsedTimeStop") == 0)
                {
                    users.Add(label);
                }
            }
            finally
            {
                RegCloseKey(key);
            }
        }

        static long ReadQword(IntPtr key, string value)
        {
            var size = 8;
            return RegQueryValueExW(key, value, IntPtr.Zero, out _, out var data, ref size) == 0 ? data : 0;
        }

        static List<string> SubKeys(string keyPath)
        {
            var names = new List<string>();
            if (RegOpenKeyExW(HKEY_CURRENT_USER, keyPath, 0, KEY_READ, out var key) != 0)
            {
                return names;
            }
            try
            {
                var buffer = new StringBuilder(1024);
                for (var i = 0; ; i++)
                {
                    var length = buffer.Capacity;
                    if (RegEnumKeyExW(key, i, buffer, ref length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                    {
                        return names;
                    }
                    names.Add(buffer.ToString(0, length));
                }
            }
            finally
            {
                RegCloseKey(key);
            }
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegOpenKeyExW(UIntPtr hKey, string subKey, int options, int samDesired, out IntPtr result);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegEnumKeyExW(IntPtr hKey, int index, StringBuilder name, ref int nameLength,
            IntPtr reserved, IntPtr className, IntPtr classLength, IntPtr lastWriteTime);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegQueryValueExW(IntPtr hKey, string valueName, IntPtr reserved, out int type, out long data, ref int dataLength);

        [DllImport("advapi32.dll")]
        static extern int RegCloseKey(IntPtr hKey);
    }
}
