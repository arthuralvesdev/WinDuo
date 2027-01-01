using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

[SupportedOSPlatform("windows")]
internal static class WindowsRegistryReader
{
    public static bool KeyExists(IntPtr rootKey, string subKey)
    {
        int status = WindowsNativeMethods.RegOpenKeyExW(rootKey, subKey, 0, WindowsNativeMethods.KeyRead, out IntPtr handle);
        if (status != 0)
        {
            return false;
        }

        _ = WindowsNativeMethods.RegCloseKey(handle);
        return true;
    }

    public static int? ReadDword(IntPtr rootKey, string subKey, string valueName)
    {
        int status = WindowsNativeMethods.RegOpenKeyExW(rootKey, subKey, 0, WindowsNativeMethods.KeyRead, out IntPtr handle);
        if (status != 0)
        {
            return null;
        }

        try
        {
            uint size = 4;
            IntPtr buffer = Marshal.AllocHGlobal(4);
            try
            {
                if (WindowsNativeMethods.RegQueryValueExW(handle, valueName, IntPtr.Zero, out uint type, buffer, ref size) != 0)
                {
                    return null;
                }

                return type == WindowsNativeMethods.RegDword ? Marshal.ReadInt32(buffer) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = WindowsNativeMethods.RegCloseKey(handle);
        }
    }

    public static string? ReadString(IntPtr rootKey, string subKey, string valueName)
    {
        int status = WindowsNativeMethods.RegOpenKeyExW(rootKey, subKey, 0, WindowsNativeMethods.KeyRead, out IntPtr handle);
        if (status != 0)
        {
            return null;
        }

        try
        {
            uint size = 0;
            if (WindowsNativeMethods.RegQueryValueExW(handle, valueName, IntPtr.Zero, out uint type, IntPtr.Zero, ref size) != 0 ||
                size == 0 ||
                (type != WindowsNativeMethods.RegSz && type != WindowsNativeMethods.RegExpandSz))
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal(checked((int)size));
            try
            {
                if (WindowsNativeMethods.RegQueryValueExW(handle, valueName, IntPtr.Zero, out _, buffer, ref size) != 0)
                {
                    return null;
                }

                return Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = WindowsNativeMethods.RegCloseKey(handle);
        }
    }

    public static bool WriteDword(IntPtr rootKey, string subKey, string valueName, int value, out int win32Error)
    {
        win32Error = WindowsNativeMethods.RegOpenKeyExW(rootKey, subKey, 0, WindowsNativeMethods.KeySetValue, out IntPtr handle);
        if (win32Error != 0)
        {
            return false;
        }

        try
        {
            int data = value;
            win32Error = WindowsNativeMethods.RegSetValueExW(
                handle,
                valueName,
                0,
                WindowsNativeMethods.RegDword,
                ref data,
                sizeof(int));

            return win32Error == 0;
        }
        finally
        {
            _ = WindowsNativeMethods.RegCloseKey(handle);
        }
    }
}
