using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Nokron.Services;

/// <summary>
/// Мост к быстрому ядру на Rust (nokron_core.dll): замеры TCP/UDP и анализ журнала.
/// Если DLL рядом нет — методы возвращают -1 / пустой JSON, программа работает как раньше.
/// </summary>
public static class RustBridge
{
    private static bool _loaded;
    private static bool _attempted;

    private static bool EnsureLoaded()
    {
        if (_attempted) return _loaded;
        _attempted = true;
        try
        {
            // рядом с exe или рядом с dll программы
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "nokron_core.dll"),
                Path.Combine(AppPaths.Root, "nokron_core.dll"),
            };
            foreach (var path in candidates)
            {
                if (File.Exists(path))
                {
                    _loaded = NativeLibrary.Load(path) != IntPtr.Zero;
                    break;
                }
            }
        }
        catch { _loaded = false; }
        return _loaded;
    }

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long nokron_measure_tcp([MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, uint timeoutMs);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long nokron_measure_udp([MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, uint timeoutMs);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_parse_log([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void nokron_free_string(IntPtr ptr);

    /// <summary>Замер TCP-connect в миллисекундах (Rust). -1 = недоступно/ошибка.</summary>
    public static long MeasureTcp(string host, ushort port, uint timeoutMs = 4000)
    {
        if (!EnsureLoaded()) return -1;
        try { return nokron_measure_tcp(host, port, timeoutMs); }
        catch { return -1; }
    }

    /// <summary>STUN UDP-RTT в миллисекундах (Rust). -1 = недоступно/ошибка.</summary>
    public static long MeasureUdp(string host, ushort port = 3478, uint timeoutMs = 3000)
    {
        if (!EnsureLoaded()) return -1;
        try { return nokron_measure_udp(host, port, timeoutMs); }
        catch { return -1; }
    }

    /// <summary>Анализ журнала на Rust: JSON {total, errors, warnings, first, last}.</summary>
    public static string ParseLog(string path)
    {
        if (!EnsureLoaded()) return "{}";
        try
        {
            var ptr = nokron_parse_log(path);
            if (ptr == IntPtr.Zero) return "{}";
            try
            {
                var bytes = new List<byte>();
                for (var i = 0; ; i++)
                {
                    var b = Marshal.ReadByte(ptr, i);
                    if (b == 0) break;
                    bytes.Add(b);
                }
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            finally { nokron_free_string(ptr); }
        }
        catch { return "{}"; }
    }
}
