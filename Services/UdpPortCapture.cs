using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Nokron.Services;

/// <summary>
/// Динамический захват UDP-портов запущенного процесса через GetExtendedUdpTable.
/// Нужен для игр с эфемерными портами: статический список их не поймает.
/// </summary>
public static class UdpPortCapture
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int UDP_TABLE_OWNER_PID = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint LocalAddr;
        public uint LocalPort;      // старший байт — порт, младший — 0
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int pdwSize, bool bOrder,
                                                   int ulAf, int tableClass, uint reserved);

    /// <summary>UDP-порты процесса: IPv4 и IPv6.</summary>
    public static List<int> GetUdpPortsByPid(int pid)
    {
        var ports = new List<int>();
        ports.AddRange(GetUdpPortsByPidAndFamily(pid, AF_INET));
        ports.AddRange(GetUdpPortsByPidAndFamily(pid, AF_INET6));
        return ports.Distinct().OrderBy(p => p).ToList();
    }

    private static List<int> GetUdpPortsByPidAndFamily(int pid, int family)
    {
        var result = new List<int>();
        var buffer = IntPtr.Zero;
        try
        {
            int size = 0;
            GetExtendedUdpTable(IntPtr.Zero, ref size, false, family, UDP_TABLE_OWNER_PID, 0);
            if (size <= 0) return result;

            buffer = Marshal.AllocHGlobal(size);
            var rc = GetExtendedUdpTable(buffer, ref size, false, family, UDP_TABLE_OWNER_PID, 0);
            if (rc != 0) return result;

            int rows = Marshal.ReadInt32(buffer);           // dwNumEntries
            var rowSize = Marshal.SizeOf<MIB_UDPROW_OWNER_PID>();
            var ptr = IntPtr.Add(buffer, 4);

            for (int i = 0; i < rows; i++)
            {
                var row = Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(IntPtr.Add(ptr, i * rowSize));
                if ((int)row.OwningPid != pid) continue;

                var port = (int)(((row.LocalPort & 0xFF) << 8) | ((row.LocalPort >> 8) & 0xFF));
                if (port > 0 && port < 65536) result.Add(port);
            }
        }
        catch { }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }

        return result.Distinct().OrderBy(p => p).ToList();
    }

    /// <summary>Все UDP-порты процесса игры (по найденным процессам).</summary>
    public static List<int> GetGameUdpPorts(GameEntry game, Action<string>? log = null)
    {
        var ports = new List<int>();
        try
        {
            var procs = SteamLibrary.FindGameProcesses(game);
            log?.Invoke($"процессов игры: {procs.Count}");
            foreach (var proc in procs)
            {
                try
                {
                    var pid = proc.Id;
                    var found = GetUdpPortsByPid(pid);
                    log?.Invoke($"PID {pid} ({proc.ProcessName}): {found.Count} UDP-портов");
                    ports.AddRange(found);
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return ports.Distinct().OrderBy(p => p).ToList();
    }

    /// <summary>Превращает список портов в компактную строку: 50000,50002 или диапазоны.</summary>
    public static string ToRanges(IReadOnlyList<int> ports, int maxRanges = 40)
    {
        if (ports.Count == 0) return string.Empty;

        var ordered = ports.Distinct().OrderBy(p => p).ToList();
        var parts = new List<string>();
        int start = ordered[0], prev = ordered[0];

        foreach (var port in ordered.Skip(1))
        {
            if (port == prev + 1) { prev = port; continue; }
            parts.Add(start == prev ? $"{start}" : $"{start}-{prev}");
            start = prev = port;
            if (parts.Count >= maxRanges) break;
        }
        parts.Add(start == prev ? $"{start}" : $"{start}-{prev}");
        return string.Join(",", parts);
    }
}
